using System;
using TianWen.Lib.Geometry;
using TianWen.Lib;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;

namespace TianWen.UI.Abstractions;

/// <summary>
/// Route-only async helper for the viewer's AI "Enhance" action, mirroring
/// <see cref="ViewerActions.PlateSolveAsync"/>: runs the <see cref="SharpenPipeline"/> on the
/// current document's linear image off the render thread, surfaces per-step progress on the
/// viewer status line, and returns a fresh enhanced document (the caller swaps it in on the
/// render thread). Lives in <c>TianWen.UI.Abstractions</c> -- it only touches
/// <see cref="SharpenPipeline"/> (which is in <c>TianWen.Lib</c>), never the ONNX/RC-Astro
/// concretions, so the abstraction layering holds.
/// </summary>
public static class EnhanceActions
{
    /// <summary>
    /// Enhances <paramref name="source"/>'s linear image with <paramref name="pipeline"/> and
    /// adopts the result into a new <see cref="AstroImageDocument"/> (carrying over WCS + file
    /// provenance). Returns <c>null</c> on cancellation, failure, or an empty result -- in every
    /// such case <see cref="ViewerState.StatusMessage"/> is set to a human-readable reason.
    /// Does NOT mutate <see cref="ViewerState.IsEnhancing"/>: the controller owns that lifecycle
    /// flag (set when the task is kicked, cleared on the render thread when the result is applied).
    /// </summary>
    /// <summary>
    /// The white balance an enhance multiplies into the linear pixels: the calibration ON DISPLAY, when it is photometric.
    /// ONE source, the document's calibration, which is a fit made here or the one the file states
    /// (<c>AstroImageDocument.AdoptStatedBalanceAsync</c>), so what the enhance bakes in is what the frame was shown with,
    /// and a master stacked with SPCC is balanced as the CLI's <c>image sharpen</c> balances it.
    /// </summary>
    /// <summary>
    /// The linear plates an enhance's ADDITIVE recombine summed into <paramref name="final"/>, the most-processed on each
    /// side as <c>RecombineStep</c> takes them, or null when the run kept no split (the whole-frame program), the frame is
    /// not colour, or its scale is not [0, 1] (the document's adopt would rescale the recombined frame and not the plates).
    /// </summary>
    internal static (Image Starless, Image Stars)? SplitPlates(SharpenResult result, Image final)
    {
        var starless = result.DenoisedStarless ?? result.DeconvolvedStarless ?? result.Starless;
        var stars = result.SharpenedStars ?? result.StarsOnly;
        if (starless is null || stars is null || final.ChannelCount < 3 || !final.IsUnitReferred
            || starless.Width != final.Width || starless.Height != final.Height
            || stars.Width != final.Width || stars.Height != final.Height)
        {
            return null;
        }
        return (starless, stars);
    }

    internal static ColourCalibration? EnhanceWhiteBalance(AstroImageDocument source, ViewerState state)
        => state.ColorCalibrationEnabled ? source.PhotometricColorCalibration : null;

    public static async Task<AstroImageDocument?> EnhanceAsync(
        AstroImageDocument source,
        ViewerState state,
        SharpenPipeline pipeline,
        EnhanceOptions options,
        DebayerAlgorithm debayerAlgorithm,
        PixelRect? crop = null,
        CancellationToken cancellationToken = default)
    {
        // A crop is applied to the INPUT, not left for the display to hide afterwards. Every enhancer
        // here is a spatial model, and the canvas ring is exact zero -- a hard cliff a CNN reads as
        // structure and smears inward, which is what a border still visible after a gradient correction
        // actually is. Note the pipeline cannot be told to ignore it instead: SharpenPipeline fills
        // non-finite samples with the channel mean at its boundary (the ONNX models and RC-Astro both
        // normalise without NaN awareness), so masking is not available, and exact zeros pass through
        // untouched.
        //
        // The result IS the crop: smaller pixels, a WCS translated to match, and SourceCrop recording
        // where it came from. Costs one full-size copy of the kept region, against a pipeline that runs
        // for a minute and a half.
        // A master released to its file is read back first, here on the run's own thread, never by a getter.
        using var pin = await source.EnsurePlanesAsync(cancellationToken).ConfigureAwait(false);
        var master = source.UnstretchedImage;
        var input = master;
        var wcs = source.Findings.Wcs;
        if (crop is { } region)
        {
            input = input.Crop(region);
            wcs = wcs?.CroppedTo(region.X, region.Y);
        }

        // The canonical program for what serves THIS input, the same one MasterPostProcessor, the
        // CLI and the enhance endpoint run (SharpenPipeline.CanonicalProgram): BlurX-first where a
        // deblurrer serves, whole-frame where no star remover does. Linear in / linear out: the viewer
        // applies its own stretch, so no final stretch step is included.
        //
        // The enhance subsumes the colour balance: a photometric SPCC triple is multiplied into the linear pixels FIRST
        // (the PixInsight order, as the stacking --enhance runs it), so every enhancer sees the colour it will be shown
        // in and the result is shown with no white balance of its own (AstroImageDocument.IsColourInPixels). Which
        // triple is EnhanceWhiteBalance's; a frame with none, or one calibrated by the sky-background estimate or
        // through a line-selective filter, is enhanced as it is and inherits the original's multiplier, as before.
        var program = pipeline.CanonicalProgram(input, options) with { WhiteBalance = EnhanceWhiteBalance(source, state) };
        // What a backend refused, asked right after the program was shaped by it: a refused StarXTerminator is the
        // whole-frame program, so no star split and no Stars dial, and it used to say only "whole frame".
        var refusals = pipeline.RefusalsFor(options);
        // The master's coverage beside the document's file, where it is on the document's grid, cut as the input was: the denoise's
        // bound reads each pixel's noise from it (#2652, SharpenCoverage). Read here, on the run's own thread.
        var coverage = SharpenCoverage.For(source.FilePath, master.Width, master.Height, crop);
        // The document's plate solution, cut as the input was: a remover that reads catalogue planes is given the frame's scene
        // from it (#2722).
        var request = new SharpenRequest(input, program.ToSteps(), Coverage: coverage, Wcs: wcs);
        // The popover's rows are the run's own steps from here, each marked done or running as the progress below moves.
        state.EnhanceRunSteps = EnhanceChoices.Rows(request.Steps);

        // Per-step progress -> viewer status line. Runs on the background thread; these scalar
        // writes to ViewerState are the only writers during the run and the render thread reads
        // snapshots (a stale read just shows a slightly old %), matching the load-task pattern.
        // SYNCHRONOUS on purpose: Progress<T> posts each report to the pool (there is no context inside
        // Task.Run), so one queued during the run can land after the final status below and leave the
        // line reading "Enhancing: ..." on a finished enhance. See SynchronousProgress.
        var progress = new SynchronousProgress<EnhanceProgress>(p =>
        {
            var overall = p.StepCount > 0
                ? (p.StepIndex + Math.Clamp(p.StepPercent, 0f, 1f)) / p.StepCount * 100f
                : 0f;
            state.EnhanceProgressPct = overall;
            state.EnhanceStepsDone = EnhanceChoices.RowsBefore(request.Steps, p.StepIndex);
            state.StatusMessage = $"Enhancing: {p.StepName} ({overall:F0}%)";
            state.NeedsRedraw = true;
        });

        SharpenResult result;
        try
        {
            result = await pipeline.ProcessAsync(request, options, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            state.StatusMessage = "Enhance cancelled";
            return null;
        }
        catch (Exception ex)
        {
            state.StatusMessage = $"Enhance failed: {StatusText.FromException(ex)}";
            return null;
        }
        finally
        {
            coverage?.Release();
        }

        if (result.Final is not { } enhanced)
        {
            state.StatusMessage = "Enhance produced no image";
            return null;
        }

        // Adopt the enhanced linear image into a fresh document (normalises to [0,1] + computes
        // stretch stats). AdoptImageAsync consumes `enhanced`, which we own outright (a pipeline
        // output, never the caller's buffer). WCS + provenance path carry over so overlays/coords
        // still resolve on the enhanced view.
        //
        // WithZeroPedestal FIRST, because a gradient-corrected frame's pedestal no longer describes
        // its pixels: the AI corrector adds its model's median back per plane and accumulates that
        // level onto the pedestal field, so the enhanced image can carry a pedestal far above its own
        // median (0.019361 against 0.00072 on the 10P drizzle master -- twenty-five times over). The
        // stretch subtracts the pedestal from the median to place its shadow point, so every channel
        // went negative and the frame rendered as a flat crimson wash. The stats are computed by the
        // adopt, so the rewrap has to happen on the way IN rather than at render time. Same call the
        // stacking preview has always made; it shares the arrays, so this costs no pixels.
        // Read BEFORE the adopt, which scales a frame not already on [0, 1] in place: the star split's plates are on the
        // pipeline's scale, so they are kept only where that scale is the document's.
        var plates = SplitPlates(result, enhanced);
        var doc = await AstroImageDocument.AdoptImageAsync(
            enhanced.WithZeroPedestal(), debayerAlgorithm, wcs, source.FilePath, crop, cancellationToken)
            .ConfigureAwait(false);
        // The star split for the render (AstroImageDocument.StarSplit): the plates the recombine added, both kept linear;
        // the stars are stretched by their own curve as they are drawn, so no display lever lifts their wings.
        if (plates is { } split)
        {
            doc.AttachStarSplit(new StarSplit(split.Starless.WithZeroPedestal(), split.Stars));
        }
        // Every canonical program runs a GradientCorrectionStep, so the background of what comes back
        // has been flattened and levelled. Nothing needs telling any more: AstroImageDocument.
        // ChannelsAlreadyAgree MEASURES that from the per-channel medians the stretch already has, so
        // the enhanced plate gets the right answer by the same route a master flattened in any other
        // tool does. The flag this used to set could only ever be right about our own output.
        state.StatusMessage = $"Enhanced ({(program.Deblur ? "BlurX-first" : program.SplitStars ? "stars split" : "whole frame")})"
            + (refusals.IsEmpty ? "" : $"; refused: {string.Join("; ", refusals)}");
        return doc;
    }
}
