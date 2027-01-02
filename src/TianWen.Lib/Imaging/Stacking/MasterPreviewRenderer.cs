using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SharpAstro.Jpeg;
using SharpAstro.Png;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.ColorCalibration;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Per-render SPCC outcome surfaced by <see cref="MasterPreviewRenderer.RenderAsync"/>
/// so the calling subcommand can emit a deterministic <c>[stack] ... SPCC=...</c>
/// summary line through its <c>IConsoleHost</c>. Keeps the SPCC diagnostic on the
/// stack command's output channel (always visible in Release) instead of relying on
/// the ILogger pipeline's Information level being enabled.
/// <para>
/// <see cref="Funnel"/> reports WHY the detected-star count dropped to
/// <see cref="InitialMatches"/> -- whether stars never found a Tycho-2 candidate,
/// were past the position tolerance, or had missing photometry. Lets the caller
/// answer "of 500 detected stars why did only N reach SPCC?" without piecing it
/// together from multiple log lines.
/// </para>
/// </summary>
public readonly record struct SpccDiagnostics(
    float WbR, float WbG, float WbB,
    int InitialMatches, int FinalMatches,
    int Iterations,
    Tycho2ColorCalibration.SpccFunnel Funnel,
    TimeSpan Elapsed);

/// <summary>
/// Result of <see cref="MasterPreviewRenderer.RenderAsync"/>: the SPCC outcome
/// (for the console summary), the <see cref="StretchUniforms"/> the master was
/// rendered with, and the white-balance triple actually used. The white balance is
/// computed ONCE, on the linear master with the stars in, before the enhance, and the
/// enhance and a per-plate stretch follow. So <see cref="MasterPostProcessor"/>
/// reuses only <see cref="WhiteBalance"/> for the <c>--split-plates</c> TIFFs --
/// each plate self-stretches its own background + MTF, sharing just the one colour
/// calibration. (NOT the full <see cref="Uniforms"/>: a plate whose background
/// differs from the master would inherit the wrong bg-neut and pick up a cast.)
/// </summary>
public readonly record struct PreviewRender(
    SpccDiagnostics? Spcc, StretchUniforms Uniforms, (float R, float G, float B)? WhiteBalance)
{
    /// <summary>
    /// The balance this render worked out itself, with where it comes from and what it holds to be white. Null where the render was handed
    /// one, and where the frame carries one in its pixels.
    /// </summary>
    public ColourCalibration? Solved { get; init; }
}

/// <summary>
/// A colour frame's white balance, solved once (<see cref="MasterPreviewRenderer.SolveWhiteBalanceAsync"/>).
/// </summary>
/// <param name="Calibration">The triple and how it was derived: SPCC, else the sky-background estimate, else none.</param>
/// <param name="Spcc">SPCC's diagnostics when SPCC answered, for the CLI summary.</param>
/// <param name="LineSelective">The light came through a line-selective filter (<see cref="FilterCurveDatabase.IsLineSelective"/>), where a
/// guess from the sky says nothing about colour (<see cref="ColourIsAGuess"/>).</param>
public readonly record struct WhiteBalanceSolve(ColourCalibration? Calibration, SpccDiagnostics? Spcc, bool LineSelective)
{
    /// <summary>
    /// The calibration to multiply into the linear pixels before an enhance (<see cref="Enhancement.WhiteBalanceStep"/>): one MEASURED
    /// from the stars, through whatever filter. The sky-background estimate is a guess about the sky and stays a display multiplier, so
    /// the linear data never carries it.
    /// </summary>
    public ColourCalibration? ToApply => Calibration is { Source: ColourCalibrationSource.Spcc } c ? c : null;

    /// <summary>
    /// Whether the balance says nothing about colour: guessed from the sky of a frame that a nebula's lines fill. A render then stretches
    /// every colour by itself, which cancels it.
    /// </summary>
    public bool ColourIsAGuess => LineSelective && Calibration is { Source: ColourCalibrationSource.SkyBackground };
}

/// <summary>How a camera and its filter together see colour (<see cref="MasterPreviewRenderer.ColourResponseAsync"/>).</summary>
public enum ColourResponse
{
    /// <summary>No curve describes this camera or its filter, so nothing can be fitted against star spectra.</summary>
    Unknown,

    /// <summary>Broad bands of the visible range: a white balance is a statement about colour.</summary>
    Broadband,

    /// <summary>A few emission lines and nothing between them (<see cref="FilterCurveDatabase.IsLineSelective"/>). The stars shine through
    /// those windows too, so a balance is measured there as well, but nothing can be told from the sky, which a nebula fills.</summary>
    LineSelective,
}

/// <summary>
/// Display-side post-processing for a stacking master: SPCC + sky-bg
/// fallback WB, background neutralisation gain solve, then a stretched
/// PNG preview with sRGB ICC. CPU-only (no GPU), so it lives in
/// <c>TianWen.Lib</c> and <see cref="MasterPostProcessor"/> drives it
/// in-pipeline: the master PNG and the <c>--split-plates</c> TIFFs all share
/// ONE WB + bg-neut solve, so the plates come out colour-matched to the PNG.
/// The viewer-side stretch math it relies on (<see cref="StretchSolver"/>)
/// moved down from <c>AstroImageDocument</c> for the same reason.
/// </summary>
public sealed class MasterPreviewRenderer(ICelestialObjectDB? catalogDb, ILogger logger)
{
    /// <summary>
    /// How every picture this renderer draws is coloured. <see cref="PictureColours.Auto"/> (the default) goes by what the image's own header
    /// states (<see cref="ImageMeta.Colours"/>), and by the frame itself where that states nothing.
    /// </summary>
    public PictureColours Colours { get; init; }

    /// <summary>
    /// What a balance this renderer measures holds to be white; null (the default) goes by the balance the image states, so a master keeps the
    /// white it was stacked with, and by the filter where it states none (<see cref="ColourWhite.For"/>). A balance that the image states, in
    /// its pixels or still to be applied, is brought to it, and one that is handed in is taken as it is.
    /// </summary>
    public ColourWhite? White { get; init; }

    /// <summary>This renderer with other colours and another white, for a host that is handed one and draws several pictures.</summary>
    public MasterPreviewRenderer With(PictureColours colours, ColourWhite? white) => new(catalogDb, logger) { Colours = colours, White = white };

    /// <summary>
    /// Render <paramref name="master"/> to a stretched preview PNG at
    /// <paramref name="outputPath"/>. Mono masters (single channel) skip
    /// WB + bg-neut entirely and just stretch on the per-channel
    /// histogram. RGB masters try SPCC (needs <paramref name="wcs"/> +
    /// <paramref name="catalogDb"/>) first, then sky-bg WB as fallback,
    /// then degrade to wb=(1,1,1) when neither has enough signal.
    /// </summary>
    /// <param name="master">Integrated master to render. Not mutated.</param>
    /// <param name="sensorMeta">Reference frame's <see cref="ImageMeta"/>.
    /// SPCC needs the sensor model + filter info, which often gets
    /// stripped through the integration pipeline; the manual test learned
    /// to fall back to the source frame's meta when the master's is
    /// empty.</param>
    /// <param name="wcs">Plate-solved WCS for the master, if available.
    /// SPCC is skipped when this is null AND <paramref name="statsWcs"/>
    /// is also null (sky-bg WB still runs).</param>
    /// <param name="statsSource">Cropped master for stats computation
    /// (per-channel background, WB star photometry, stretch shadows /
    /// midtones / rescale). Null falls back to <paramref name="master"/>.
    /// Used so the full-canvas render inherits its colour balance from
    /// the well-covered autocrop region instead of being polluted by
    /// the NaN / zero-coverage edges.</param>
    /// <param name="statsWcs">WCS for <paramref name="statsSource"/> when
    /// it differs from the master (the autocrop is re-solved against the
    /// cropped pixel grid so its CRPIX is offset). Falls back to
    /// <paramref name="wcs"/> when null, which is correct whenever
    /// <paramref name="statsSource"/> is null or shares the master's
    /// grid.</param>
    /// <param name="outputPath">PNG path to write.</param>
    /// <param name="whiteBalanceOverride">When set, this exact WB triple is used and the
    /// SPCC / sky-bg solve is skipped -- the per-plate stretch path passes the one shared
    /// SPCC balance so each plate self-stretches its own background + MTF while inheriting
    /// the master's colour calibration. Null = solve the WB from this image.</param>
    /// <param name="colourIsAGuess">The supplied triple says nothing about colour (<see cref="WhiteBalanceSolve.ColourIsAGuess"/>), so
    /// every colour is stretched by itself unless another look was chosen.</param>
    /// <param name="maskedBoost">Opt-in masked finish (saturation and contrast against the background), the stretch's own
    /// stage (<see cref="StretchUniforms.FinishContrast"/>, <see cref="Image.ApplyFinish"/>), the one the viewer's Tone
    /// popover drives. Display-render stage only: the linear FITS / EXR masters and the split-plate TIFFs are never touched.
    /// Null or all-identity = the render path is byte-identical to before this option existed.</param>
    /// <param name="ultraHdrPath">When set, ALSO writes an Ultra HDR (gain-map / hdrgm 1.0)
    /// JPEG to this path alongside the PNG. The SDR base is the same stretched raster the PNG
    /// carries; the HDR rendition recovers the highlights the MTF stretch clipped (see
    /// <see cref="Image.RenderHdrLinearRgb"/>). Display-referred raster only -- never the
    /// linear FITS/EXR masters or the split-plate TIFFs. Null = no gain-map JPEG.</param>
    /// <param name="ultraHdrQuality">Baseline-JPEG quality (1..100) for both Ultra HDR
    /// renditions. Default 90 (the encoder's default).</param>
    /// <param name="backgroundSky">Where the background reduce takes the stretched sky (<see cref="StretchUniforms.BackgroundSky"/>),
    /// the viewer's Background popover: 1, the default, leaves every caller's render as it was. SDR PNG and PNG-PQ only.</param>
    /// <param name="starScreen">A star split's LINEAR stars plate and its strength, stretched and screened over the render
    /// as the viewer's star split does (<see cref="ScreenedStars"/>, <see cref="Image.ScreenStars"/>), with
    /// <paramref name="master"/> as the starless plate. SDR PNG and PNG-PQ only; the Ultra HDR gain map ignores it.
    /// Null = no screen.</param>
    /// <returns>SPCC diagnostics when SPCC ran and produced a gain triple; null when
    /// SPCC was skipped (mono master, missing WCS / catalog, insufficient throughput
    /// data, fewer than 3 stars, or a WB override was supplied).</returns>
    public async Task<PreviewRender> RenderAsync(
        Image master,
        ImageMeta sensorMeta,
        WCS? wcs,
        Image? statsSource,
        string outputPath,
        WCS? statsWcs = null,
        bool hdr10Pq = false,
        float peakNits = 1000f,
        bool gamutToBt2020 = true,
        (float R, float G, float B)? whiteBalanceOverride = null,
        MaskedBoostOptions? maskedBoost = null,
        string? ultraHdrPath = null,
        int ultraHdrQuality = 90,
        ScreenedStars? starScreen = null,
        float backgroundSky = 1f,
        Image? saturationMap = null,
        bool colourIsAGuess = false,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();

        // INTERIOR HOLES ARE FILLED BEFORE ANYTHING READS A PIXEL, stats included, which is the rule
        // `AstroImageDocument.AdoptImageAsync` has had since 8.0 and which no headless render obeyed.
        // A NaN is honest in the linear master and unrenderable in a picture: the Great Orion master
        // carries 1,853 of them in a 64 x 68 box at the Trapezium, where the core saturates in the subs
        // and rejection took every sample, and they reached the PNG as a blue-and-yellow speck on the
        // brightest part of the frame. They also poison the statistics the stretch is solved from.
        // Nothing is mutated: a frame with no hole is returned unchanged and never copied.
        var filledMaster = master.WithInteriorHolesFilled();
        if (!ReferenceEquals(filledMaster, master))
        {
            logger.LogInformation("  [holes] interior NaN filled for the display render (the linear master keeps them)");
        }
        master = filledMaster;
        statsSource = statsSource?.WithInteriorHolesFilled();

        var stats = statsSource ?? master;
        // When stats is just master, statsWcs naturally collapses to wcs.
        // When the caller passes an autocrop as stats, they should pass
        // its re-solved WCS too -- the autocrop's CRPIX is offset relative
        // to the full canvas so SPCC needs the cropped WCS to project
        // catalogue stars onto the cropped pixel grid.
        var effectiveWcs = statsWcs ?? wcs;

        var (uniforms, spccDiagnostics, wbGains, solved) = await ComputeStretchUniformsAsync(
            master, stats, effectiveWcs, sensorMeta, whiteBalanceOverride, colourIsAGuess, ct, saturationMap);

        // ------------------------------------------------------------
        // Render PNG from the computed uniforms.
        // ------------------------------------------------------------
        var renderSw = Stopwatch.StartNew();
        var (channelCount, width, height) = master.Shape;
        // 16-bit per channel via SharpAstro.Png 3.0's EncodeRgba16 path.
        // 65,536 levels per channel eliminates the banding the 8-bit path
        // produced on smooth nebula gradients (visible after MTF stretch).
        //
        // Colour signalling: PNG-3 cICP -- 4-byte chunk instead of an ICC
        // profile. Default is {sRGB primaries, sRGB transfer, RGB, full
        // range} for SDR display-referred output. When hdr10Pq=true, the
        // rgba buffer is re-encoded to BT.2020+PQ via Bt2020Pq.EncodeInPlace
        // and tagged with cICP Hdr10Pq -- modern browsers + HDR displays
        // interpret it as actual HDR. peakNits sets the "1.0 stretched
        // value -> X nits" mapping (default 1000 nits, cinema HDR10).
        var rgba = new ushort[width * height * 4];
        // The masked finish (saturation and contrast against the background) is the STRETCH's own stage, the one the
        // viewer's Tone popover drives (StretchUniforms.FinishContrast / FinishSaturation, Image.ApplyFinish, the shader's
        // applyFinish), so a render here and the viewer's show the same picture. It runs in SDR display-referred space,
        // before the (optional) PQ re-encode below, where the manual Affinity masked-contrast-boost and saturation layers
        // sit. Its mask's background is the post-stretch background, measured as the viewer measures it.
        var finishBackground = 0.25f;
        if (maskedBoost is { IsNoOp: false } boost)
        {
            uniforms = uniforms with { FinishContrast = MaskedBoostOptions.ToFinishContrast(boost.ContrastBoost), FinishSaturation = boost.Saturation };
            finishBackground = PostStretchBackground(stats, uniforms);
            logger.LogInformation("  [finish] saturation={Sat:F2} contrast={Con:F2} background={Bg:F3}",
                boost.Saturation, uniforms.FinishContrast, finishBackground);
        }
        // The background reduce, as the viewer's: anchored on the post-stretch sky, measured as the viewer measures it.
        if (backgroundSky < 1f)
        {
            uniforms = uniforms with { BackgroundSky = backgroundSky };
            if (maskedBoost is not { IsNoOp: false })
            {
                finishBackground = PostStretchBackground(stats, uniforms);
            }
            logger.LogInformation("  [reduce] sky {Sky:F3} to {Reduced:F3} (level {Level:F3})",
                finishBackground, uniforms.ReducedBackground(finishBackground), backgroundSky);
        }
        // A measured balance reaches the picture through its own pixels, its stretch, or (another white than the pixels hold) both. The stars
        // screened over it pass neither, so they are brought to the same balance here. Beside a picture that holds one in its pixels a stars
        // plate that says nothing of its own is left as it is: it may well hold the same.
        var inPicture = master.ImageMeta.ColourCalibration is { Applied: true } held ? held.Gains : ((float R, float G, float B)?)null;
        if (wbGains is { } shown && !colourIsAGuess && solved is not { Source: ColourCalibrationSource.SkyBackground }
            && starScreen is { } laidOver && (inPicture is null || laidOver.Stars.ImageMeta.ColourCalibration is { Applied: true }))
        {
            var (r, g, b) = inPicture ?? (1f, 1f, 1f);
            starScreen = laidOver.Balanced(new ColourCalibration(shown.R * r, shown.G * g, shown.B * b, ColourCalibrationSource.Spcc));
        }
        // The dust lanes, looked for in the picture as its stretch and its reduced sky show it, so after both are settled.
        if (maskedBoost is { DustAmount: > 0f and var dustAmount })
        {
            uniforms = uniforms with { DustAmount = dustAmount, Dust = DustMap.Of(master, stars: null, uniforms, finishBackground) };
            logger.LogInformation("  [dust] dark structures drawn {Amount:F2} deeper", dustAmount);
        }
        master.RenderStretchedRgba16(uniforms, rgba, curvesMidpoint: finishBackground, starScreen: starScreen);
        // Ultra HDR (gain-map JPEG) emit -- taken from the sRGB `rgba` here, BEFORE any PQ
        // re-encode below mutates it in place. Shares the one stretch solve with the PNG,
        // and recovers the highlights the SDR stretch clipped (see RenderHdrLinearRgb).
        if (ultraHdrPath is { Length: > 0 })
        {
            await WriteUltraHdrAsync(master, uniforms, rgba, width, height, peakNits, ultraHdrQuality, ultraHdrPath, ct);
        }
        CicpChunk cicp;
        if (hdr10Pq)
        {
            Bt2020Pq.EncodeInPlace(rgba, peakNits, gamutToBt2020);
            // BT.2020 + PQ is canonical HDR10. sRGB-primaries + PQ is the
            // "narrow-gamut HDR" variant (cICP {1, 16, 0, 1}) -- non-standard
            // but valid PNG-3 / ICC v4.4 and avoids gamut-mismatch
            // desaturation on consumer HDR pipelines that don't apply the
            // inverse BT.2020-to-display matrix on output.
            cicp = gamutToBt2020 ? CicpChunk.Hdr10Pq : CicpChunk.SrgbPq;
        }
        else
        {
            cicp = CicpChunk.Srgb;
        }
        // Empty outputPath = solve-only: the caller (MasterPostProcessor) just needs
        // the uniforms to stretch the split plates, e.g. --split-plates with
        // --output-format exr/none. Skip the PNG write in that case.
        if (outputPath is { Length: > 0 })
        {
            var png = PngWriter.EncodeRgba16(rgba, width, height, DisplayRasterExport.Png16Options(cicp));
            await File.WriteAllBytesAsync(outputPath, png, ct);
            logger.LogInformation("  wrote {Path} ({TotalMs} ms render+encode)",
                outputPath, renderSw.ElapsedMilliseconds);
        }

        logger.LogInformation("  [preview] total {Ms} ms", sw.ElapsedMilliseconds);

        return new PreviewRender(spccDiagnostics, uniforms, wbGains) { Solved = solved };
    }

    /// <summary>
    /// Assembles an Ultra HDR (Android Ultra HDR v1 / Adobe hdrgm 1.0) gain-map JPEG from the
    /// already-rendered SDR raster: down-convert the 16-bit sRGB buffer to the 8-bit SDR base,
    /// render the highlight-recovering HDR-linear rendition (<see cref="Image.RenderHdrLinearRgb"/>),
    /// fit the gain map (<c>JpegGainMap.Compute</c>), encode both renditions as baseline JPEG
    /// (<c>JpegEncoder.Encode</c>), and splice the GContainer XMP + MPF (<c>JpegGainMap.Assemble</c>).
    /// The gain map is ~0 over the faint nebula (so SDR viewers and HDR viewers agree there) and
    /// carries boost only where the SDR stretch clipped, so the file is a superset of the SDR PNG:
    /// legacy viewers see the base, HDR viewers recover the core structure the stretch flattened.
    /// </summary>
    private async Task WriteUltraHdrAsync(
        Image master, StretchUniforms uniforms, ushort[] rgba, int width, int height,
        float peakNits, int quality, string outputPath, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var pixelCount = width * height;

        // SDR base: 16-bit sRGB RGBA -> 8-bit sRGB RGB. This IS the base rendition the gain
        // map reconstructs from, so it carries the same display look as the SDR PNG.
        // The base is emitted deliberately untagged (JpegEncodeOptions has no ICC slot): an
        // untagged JPEG is sRGB by universal convention, every Ultra HDR reader assumes an
        // sRGB base, and this matches what libultrahdr itself writes. Our whole render path is
        // sRGB/BT709, so an ICC tag would add nothing while risking an APP2 clash with the
        // gain map's MPF/XMP markers. Tagging (or a wide-gamut base) is deferred until we ever
        // render a non-sRGB display master -- see docs/plans/image-codecs-facade.md.
        var sdr8 = new byte[pixelCount * 3];
        for (var i = 0; i < pixelCount; i++)
        {
            var s = i * 4;
            var d = i * 3;
            sdr8[d] = To8(rgba[s]);
            sdr8[d + 1] = To8(rgba[s + 1]);
            sdr8[d + 2] = To8(rgba[s + 2]);
        }

        // HDR-linear rendition (1.0 = SDR white). SDR reference white per ITU-R BT.2408 is
        // 203 nits, so peakNits sets the linear display headroom the cores roll off toward.
        var headroom = MathF.Max(peakNits / 203f, 1f);
        var hdr = new float[pixelCount * 3];
        master.RenderHdrLinearRgb(uniforms, rgba, hdr, headroom);

        // Fit the gain map, encode both renditions (baseline JPEG), splice Ultra HDR v1.
        var gm = JpegGainMap.Compute(hdr, sdr8, width, height);
        var opts = new JpegEncodeOptions { Quality = quality };
        var baseJpeg = JpegEncoder.Encode(sdr8, width, height, 3, opts);
        var mapJpeg = JpegEncoder.Encode(gm.GainMapGray8, gm.Width, gm.Height, 1, opts);
        var uhdr = JpegGainMap.Assemble(baseJpeg, mapJpeg, gm.Metadata);
        await File.WriteAllBytesAsync(outputPath, uhdr, ct);

        logger.LogInformation(
            "  wrote {Path} (Ultra HDR gain-map JPEG, q{Q}, headroom {H:F1}x, capMax {Cap:F2}, {Ms} ms)",
            outputPath, quality, headroom, gm.Metadata.HdrCapacityMax, sw.ElapsedMilliseconds);

        // 16-bit -> 8-bit with round-to-nearest ((v*255 + 32767) / 65535).
        static byte To8(ushort v) => (byte)((v * 255 + 32767) / 65535);
    }

    /// <summary>
    /// Stretches <paramref name="plate"/> (a stars-only or starless lineage plate) for the
    /// <c>--split-plates</c> export and writes a display-referred float TIFF (sRGB ICC) for
    /// Photoshop / Affinity layering. The plate SELF-STRETCHES -- its own per-channel
    /// background neutralisation + shadow/MTF, computed from its own pixels -- and only the
    /// <paramref name="sharedWhiteBalance"/> (the master's one SPCC triple) is shared, so
    /// each plate's background lands neutral while the star colours stay on the master's
    /// colour calibration. (Sharing the master's FULL stretch instead would inherit its
    /// bg-neut, which double-corrects a plate whose own background differs and produces a
    /// cast.) The stretch is the exact CPU mirror of the PNG render
    /// (<see cref="Image.RenderStretchedRgba16"/>), 16-bit per channel -> [0,1] float. The
    /// input <paramref name="plate"/> is not mutated.
    /// </summary>
    public async Task RenderStretchedPlateTiffAsync(
        Image plate, (float R, float G, float B)? sharedWhiteBalance, string tiffPath, bool colourIsAGuess = false, CancellationToken ct = default)
    {
        // Per-plate solve: WB is supplied (shared), bg-neut + shadow/MTF come from the
        // plate's own statistics. No WCS / catalog -- the WB override skips SPCC.
        var (uniforms, _, _, _) = await ComputeStretchUniformsAsync(
            plate, plate, effectiveWcs: null, plate.ImageMeta, sharedWhiteBalance, colourIsAGuess, ct);

        var (channelCount, width, height) = plate.Shape;
        var rgba = new ushort[width * height * 4];
        plate.RenderStretchedRgba16(uniforms, rgba);

        // RGBA16 -> [0,1] float Image (R[,G,B]; alpha dropped). Mono plate keeps 1
        // channel; colour keeps 3. WriteStretchedTiffAsync writes the floats verbatim.
        var stretched = StretchedImageFromRgba16(rgba, channelCount, width, height, plate.ImageMeta);
        try
        {
            await stretched.WriteStretchedTiffAsync(tiffPath, ct);
            logger.LogInformation("  wrote {Path} (split plate, self-stretch + shared WB)", tiffPath);
        }
        finally
        {
            stretched.Release();
        }
    }

    /// <summary>
    /// RGBA16 -> [0, 1] float <see cref="Image"/> (R[,G,B]; alpha dropped). Mono keeps 1
    /// channel (RenderStretchedRgba16 replicates gray into R/G/B, so channel 0 carries it);
    /// colour keeps 3. The single rgba-to-Image conversion shared by the split-plate TIFF
    /// export and the masked-boost stage.
    /// </summary>
    internal static Image StretchedImageFromRgba16(ushort[] rgba, int channelCount, int width, int height, ImageMeta meta)
    {
        var outCh = channelCount >= 3 ? 3 : 1;
        var data = Image.CreateChannelData(outCh, height, width);
        for (var y = 0; y < height; y++)
        {
            var row = y * width;
            for (var x = 0; x < width; x++)
            {
                var i = (row + x) * 4;
                data[0][y, x] = rgba[i] / 65535f;
                if (outCh == 3)
                {
                    data[1][y, x] = rgba[i + 1] / 65535f;
                    data[2][y, x] = rgba[i + 2] / 65535f;
                }
            }
        }
        return new Image(data, BitDepth.Float32, 1f, 0f, 0f, meta);
    }

    /// <summary>
    /// Rewraps <paramref name="img"/> with a zero pedestal so the stretch sees one (see the rationale
    /// in <see cref="ComputeStretchUniformsAsync"/>, and the fuller one on
    /// <see cref="Image.WithZeroPedestal"/>).
    /// </summary>
    /// <remarks>
    /// Hoisted onto <see cref="Image"/> once the VIEWER needed it too: an enhanced document reaches
    /// the GPU stretch by a different path, and it rendered as a flat colour wash for exactly the
    /// reason this call exists here.
    /// </remarks>
    private static Image WithZeroPedestal(Image img) => img.WithZeroPedestal();

    /// <summary>
    /// <paramref name="stats"/> carried into the coordinates the pixels are in after the background neutralisation
    /// (<c>norm * bn + (1 - bn)</c>), so a stretch's black point lands where the shader sees the sky. Shared with
    /// <see cref="ThumbnailRenderer"/>, which draws a calibrated master as this renderer does.
    /// </summary>
    internal static ChannelStretchStats[] PreNeutralised(ReadOnlySpan<ChannelStretchStats> stats, (float R, float G, float B)? backgroundNeutralization)
    {
        var (bgR, bgG, bgB) = backgroundNeutralization ?? (1f, 1f, 1f);
        var adjusted = new ChannelStretchStats[stats.Length];
        for (var c = 0; c < adjusted.Length; c++)
        {
            var s = stats[c];
            var bn = c switch { 0 => bgR, 1 => bgG, 2 => bgB, _ => 1f };
            adjusted[c] = new ChannelStretchStats(s.Pedestal, s.Median * bn + (1f - bn), s.Mad * MathF.Abs(bn));
        }
        return adjusted;
    }

    /// <summary>
    /// The post-stretch background of <paramref name="stats"/> under <paramref name="uniforms"/>, the level the finish's mask
    /// and the curve boost pivot on: its background region scanned as the solve scans it (zero pedestal), then carried through
    /// the stretch by <see cref="StretchUniforms.ComputePostStretchBackground"/>, the same call the viewer makes.
    /// </summary>
    internal static float PostStretchBackground(Image stats, in StretchUniforms uniforms)
    {
        var zeroPedestal = WithZeroPedestal(stats);
        var (perChannel, luma) = zeroPedestal.ScanBackgroundRegion(new float[zeroPedestal.ChannelCount]);
        return uniforms.ComputePostStretchBackground(perChannel, luma);
    }

    /// <summary>
    /// The shared solve behind both <see cref="RenderAsync"/> (PNG) and
    /// <see cref="RenderStretchedPlateTiffAsync"/> (split-plate TIFF): scan the per-channel
    /// background, settle the white balance, derive the MinPivot bg-neut, and build the
    /// per-channel stretch uniforms -- the single source of the bg-neut + stretch math so
    /// the PNG and the plates never drift. White balance is either SOLVED here (SPCC needs
    /// <paramref name="effectiveWcs"/> + the catalog DB and stars in <paramref name="statsImage"/>;
    /// sky-bg WB is the fallback) or SUPPLIED via <paramref name="wbOverride"/> (the one
    /// shared SPCC triple, so a split plate self-stretches its own background + MTF while
    /// keeping the master's colour calibration). Stats come from <paramref name="statsImage"/>;
    /// the uniforms are sized to <paramref name="renderImage"/> (the image that will be
    /// stretched). Returns the uniforms, the SPCC diagnostics (null when WB was supplied or
    /// SPCC was skipped), the WB actually used (so the caller can share it across plates), and
    /// the whole of a balance solved here.
    /// </summary>
    private async Task<(StretchUniforms Uniforms, SpccDiagnostics? Spcc, (float R, float G, float B)? Wb, ColourCalibration? Solved)>
        ComputeStretchUniformsAsync(
            Image renderImage,
            Image statsImage,
            WCS? effectiveWcs,
            ImageMeta sensorMeta,
            (float R, float G, float B)? wbOverride,
            bool colourIsAGuess,
            CancellationToken ct,
            Image? saturationMap = null)
    {
        SpccDiagnostics? spccDiagnostics = null;
        ColourCalibration? solved = null;

        // Force the stretch to a ZERO pedestal. The pedestal (MinValue/MaxValue)
        // is subtracted from the per-channel median inside
        // GetPedestralMedianAndMADScaledToUnit; for a GraXpert-flattened master
        // the floor sits at ~half-scale, so subtracting it leaves the faint
        // per-channel medians as tiny near-zero residues where small absolute
        // differences EXPLODE in relative terms (R-ped=0.012 vs G-ped=0.002 ->
        // 6x -> green crushed) or go negative (drizzle median 0.012 - pedestal
        // 0.164 -> the whole frame renders black). The auto-stretch's own
        // shadow clipping (median - k*MAD) already removes the black point, so
        // the floor is just a uniform DC offset best left in place. Rewrapping
        // with MinValue=0 (a cheap view-share, no pixel copy) makes the enhanced
        // master behave exactly like the proven raw-master path (which only ever
        // worked because raw masters happen to have MinValue ~ 0). The render
        // images themselves are stretched elsewhere with the resulting
        // Pedestal=0 uniform, so render + stats stay in one coordinate space.
        var stats = WithZeroPedestal(statsImage);

        // ------------------------------------------------------------
        // Scan per-channel background medians (anchor the bg-neut gains).
        // The shader applies bg-neut to norm = raw*NormFactor - Pedestal;
        // with the zero-pedestal stats above, Pedestal == 0 so the absolute
        // background ScanBackgroundRegion returns (zero pedestal in) IS the
        // shader's coordinate space -- no mismatch.
        // ------------------------------------------------------------
        float[]? perChannelBg = null;
        if (stats.ChannelCount >= 3)
        {
            var pedestals = new float[stats.ChannelCount];
            (perChannelBg, _) = stats.ScanBackgroundRegion(pedestals);
            logger.LogInformation("  [bgScan] bg=({R:F4}, {G:F4}, {B:F4})",
                perChannelBg[0], perChannelBg[1], perChannelBg[2]);
        }

        // ------------------------------------------------------------
        // White balance: a supplied (shared) triple short-circuits the
        // solve -- that is the per-plate path, where the master's one
        // SPCC balance is reused and only the bg-neut + stretch below
        // are recomputed from this plate's own pixels. A frame whose
        // balance is already in its pixels is shown as it is. Otherwise
        // SPCC first, sky-bg fallback, else identity
        // (SolveWhiteBalanceCoreAsync). All photometry / catalog / sky-bg
        // sampling runs on `stats`, not `renderImage`, so the gains are
        // anchored to the well-covered region.
        // ------------------------------------------------------------
        // A supplied triple's caller says whether it is a guess, and a solve here says it of its own.
        var colourIsNotPhotometric = false;
        // The balance measured on the stars of this picture, whoever measured it: how strongly its colours stand beside each other (PaletteLook).
        var ofItsStars = stats.ImageMeta.ColourCalibration;

        (float R, float G, float B)? wbGains = null;
        if (stats.ImageMeta.ColourCalibration is { Applied: true } inPixels)
        {
            // The balance is already IN the pixels (an enhanced master whose SPCC was applied to its linear data before
            // the enhance), so the frame is shown as it is. Identity rather than none: a calibration IS active, which is
            // what makes the stretch Linked, and solving one again here would fit SPCC on enhanced stars.
            //
            // CHECKED BEFORE A SUPPLIED TRIPLE, which must not stack on it. A caller handing the enhanced frame the
            // balance it rendered the linear one with (`image render --white-balance`, as the dataset gallery does)
            // applied it twice: R x 1.65^2 and B x 2.0^2 on an Omega Centauri master, a magenta cluster over a sky the
            // neutralisation kept grey. MasterPostProcessor already passed none here; now no caller can.
            // Another white is the ratio of the two whites' gains on top, the same for every pixel, so it can still be had.
            var towards = await AgainstWhiteAsync(inPixels, White, sensorMeta, ct);
            wbGains = (towards.R / inPixels.R, towards.G / inPixels.G, towards.B / inPixels.B);
            logger.LogInformation("  [WB] {Source} white balance ({R:F3}, {G:F3}, {B:F3}) already in the pixels; rendered {How}{Ignored}",
                ColourCalibration.CardOf(inPixels.Source), inPixels.R, inPixels.G, inPixels.B,
                towards.White == inPixels.White ? "as it is" : $"against {towards.White.Words}",
                wbOverride is null ? "" : ", the supplied triple ignored");
        }
        else if (wbOverride is { } shared)
        {
            wbGains = shared;
            colourIsNotPhotometric = colourIsAGuess;
            ofItsStars = colourIsAGuess ? null : new ColourCalibration(shared.R, shared.G, shared.B, ColourCalibrationSource.Spcc)
            {
                White = White ?? (ofItsStars is { Source: ColourCalibrationSource.Spcc } stated ? stated.White : ColourWhite.For(await IsLineSelectiveAsync(sensorMeta, stats.ChannelCount, ct))),
            };
            logger.LogInformation("  [WB] shared white balance ({R:F3}, {G:F3}, {B:F3}) -- plate self-stretches its own bg + MTF",
                shared.R, shared.G, shared.B);
        }
        else if (stats.ChannelCount >= 3)
        {
            var (throughputs, lineSelective) = await ChannelThroughputsAsync(stats.ChannelCount, sensorMeta, ct);
            var solve = await SolveWhiteBalanceCoreAsync(stats, effectiveWcs, throughputs, lineSelective, ct, saturationMap);
            solved = solve.Calibration;
            ofItsStars = solved;
            wbGains = solved?.Gains;
            spccDiagnostics = solve.Spcc;
            colourIsNotPhotometric = solve.ColourIsAGuess;
        }

        // ------------------------------------------------------------
        // Bg-neut gains. The shader applies bg-neut BEFORE WB:
        //   out = (raw * bn + (1 - bn)) * wb
        // The post-WB MinPivot solve lives in BackgroundNeutralization.ComputeGains
        // (one home for the pivot1 math); passing the WB makes the background neutral
        // AFTER the shader's per-channel WB multiply.
        // ------------------------------------------------------------
        (float R, float G, float B)? bgGains = null;
        if (perChannelBg is { Length: >= 3 } bg)
        {
            var wb = wbGains ?? (1f, 1f, 1f);
            var gains = BackgroundNeutralization.ComputeGains(bg, BackgroundNeutralizationMethod.MinPivot, wb);
            bgGains = gains;
            var pivot = MathF.Min(bg[0] * wb.R, MathF.Min(bg[1] * wb.G, bg[2] * wb.B));
            logger.LogInformation("  [bgNeut/MinPivot-postWB] target={Target:F4} gains=({R:F3}, {G:F3}, {B:F3})",
                pivot, gains.R, gains.G, gains.B);
        }

        // ------------------------------------------------------------
        // Per-channel stretch uniforms (sized to the render image).
        // Stretch uniforms carry bg-neut + WB so the shader runs
        // per-channel-normalize -> bg-neut -> WB -> shadow/MTF. Mono
        // short-circuits to a single-channel stretch.
        // ------------------------------------------------------------
        var channelCount = renderImage.ChannelCount;
        var baseStats = StretchSolver.CollectPerChannelStats(stats, channelCount);
        var perChannelStats = PreNeutralised(baseStats, bgGains);
        // LINKED for a photometric white balance, so the balance this method just went to the
        // trouble of measuring actually reaches the PNG. Unlinked auto-normalises each channel
        // against its own stats and therefore absorbs any per-channel gain: three very different
        // SPCC triples (1.003/1/0.999, 0.341/1/0.850, 0.536/1/1.186) rendered to within noise of
        // each other here -- mean channel values identical to 0.02 of a byte -- so SPCC's colour
        // never reached this output at all, and anything judging a WB change from one of these PNGs
        // was measuring nothing.
        //
        // Linked shares ONE curve across the channels (see StretchSolver), which is PixInsight's
        // linked STF and the order the rest of the pipeline already assumes: background
        // neutralisation flattens the sky (applied below, and pre-folded into the stats above), then
        // the shared curve lets the calibrated channels keep their relative levels.
        //
        // THE CHOICE IS StretchModeExtensions.ResolveAuto's, NOT A LITERAL HERE, and the person's own comes first: this
        // renderer's, else what the image's header states. Where neither says anything a balance measured from the stars is
        // shown, through a filter that passes lines only too. Such a master once rendered teal that way: Linked takes ONE
        // shadow point from the mean of three medians, and on a 3 nm L-Ultimate master whose SPCC triple came out
        // (1.136, 1.000, 1.860) red CLIPPED TO ZERO once the enhance had shrunk the MAD. The black point has since been sized
        // by the noise that the data had before the enhance (noiseScale below, NOISERED), so skies that are level to within
        // that noise stay above it; until 2026-12-31 the balance was refused there as well, for a fit of nothing, which it is
        // not.
        //
        // ALL FOUR INPUTS OF THE FRAME, the same four the viewer resolves from. The fourth is whether the frame's
        // own backgrounds are already level (StretchSolver.ChannelsAgree over the UNADJUSTED medians,
        // before this method's own neutralisation is folded in), which makes a levelled colour master
        // with no calibration to show render Linked rather than have three curves fitted to the noise
        // between channels that already agree. It was measured on the viewer's document alone until
        // the headless render was found resolving from three inputs where the viewer used four.
        var channelsAlreadyAgree = StretchSolver.ChannelsAgree(baseStats);
        var stretchMode = StretchMode.Auto.ResolveAuto(
            isColour: stats.ChannelCount >= 3,
            calibrationActive: wbGains is not null,
            colourIsNotPhotometric: colourIsNotPhotometric,
            channelsAlreadyAgree: channelsAlreadyAgree,
            colours: Colours is PictureColours.Auto ? stats.ImageMeta.Colours : Colours);
        logger.LogInformation("  [stretch] {Mode}{Why}", stretchMode,
            colourIsNotPhotometric ? ": the filter passes lines only and the balance is a guess from the sky, which says nothing about colour" : "");
        // A palette is laid on lines that are apart and equally bright (PaletteLook), so the stretch is solved from the picture with its lines apart.
        PaletteLook? look = null;
        if (stretchMode.Palette is not null)
        {
            look = await PaletteLook.OfAsync(stats, sensorMeta with { ColourCalibration = ofItsStars, LinesApart = stats.ImageMeta.LinesApart }, ct);
            perChannelStats = PreNeutralised(look.Stats, bgGains);
        }
        var uniforms = StretchSolver.ComputeStretchUniforms(
            stretchMode,
            StretchParameters.Default,
            perChannelStats,
            lumaStats: null,
            imageMaxValue: renderImage.MaxValue,
            whiteBalance: wbGains,
            noiseScale: renderImage.ImageMeta.NoiseReduction,
            imageUnitReferred: renderImage.IsUnitReferred);
        if (bgGains is { } bg2)
        {
            uniforms = uniforms with { BackgroundNeutralization = bg2 };
        }
        if (look is not null)
        {
            uniforms = look.On(uniforms);
            logger.LogInformation("  [palette] {Palette}: {Lines}; {Oxygen}", uniforms.Palette?.Name, look.Words, uniforms.Oxygen.Words);
        }
        return (uniforms, spccDiagnostics, wbGains, solved);
    }

    /// <summary>
    /// Solves the white balance of a colour frame ONCE, the same solve a render runs: SPCC against the catalogue where the
    /// frame has a plate solution and enough stars, the sky-background estimate where it does not, and whether the light
    /// came through a line-selective filter. A host enhancing a master calls this on the LINEAR master first and multiplies
    /// <see cref="WhiteBalanceSolve.ToApply"/> into it (<see cref="Enhancement.WhiteBalanceStep"/>), so the enhance sees
    /// balanced colour and nothing solves SPCC again on stars the enhance has reshaped.
    /// </summary>
    /// <param name="image">The frame to solve on, in the units it will be enhanced in; its interior holes are filled for
    /// the solve only, as a render fills them.</param>
    /// <param name="wcs">Its plate solution, or null (SPCC is then skipped and the sky-background estimate answers).</param>
    /// <param name="sensorMeta">The capture's metadata, which names the sensor and the filter (see <see cref="RenderAsync"/>).</param>
    /// <param name="ct">Cancels the solve.</param>
    /// <param name="saturationMap">The master's saturation sidecar (<see cref="IntegrationFitsWriter.TryReadSaturationMap"/>),
    /// cropped as <paramref name="image"/> is; SPCC drops a star whose aperture touches a pixel it marks. Null keeps the peak gate alone.</param>
    /// <returns>No calibration for a frame of fewer than three channels.</returns>
    public async Task<WhiteBalanceSolve> SolveWhiteBalanceAsync(Image image, WCS? wcs, ImageMeta sensorMeta, CancellationToken ct = default, Image? saturationMap = null)
    {
        if (image.ChannelCount < 3)
        {
            return default;
        }
        var stats = WithZeroPedestal(image.WithInteriorHolesFilled());
        var (throughputs, lineSelective) = await ChannelThroughputsAsync(stats.ChannelCount, sensorMeta, ct);
        return await SolveWhiteBalanceCoreAsync(stats, wcs, throughputs, lineSelective, ct, saturationMap);
    }

    /// <summary>
    /// A white balance a frame STATES (its <c>WB*</c> cards, or a triple a caller inherited) when it may be multiplied into
    /// the linear pixels before an enhance, else null: an SPCC fit, not yet applied, through a throughput the capture's
    /// metadata shows, which is the throughput SPCC itself integrates (a colour frame naming no filter
    /// reads as unfiltered, as its fit did). A capture no curve describes has none to show, so its triple stays a display
    /// multiplier, as the sky-background estimate always does (<see cref="WhiteBalanceSolve.ToApply"/>
    /// is the same rule for a balance solved here).
    /// </summary>
    /// <param name="stated">The balance, or null for none.</param>
    /// <param name="sensorMeta">The capture's metadata, which names the camera and the filter.</param>
    /// <param name="white">The white the result is to hold, which the stated gains are brought to without a star being looked at again
    /// (<see cref="Tycho2ColorCalibration.WithWhite"/>); null takes the balance as it is stated.</param>
    /// <param name="ct">Cancels the load of the curves.</param>
    public static async Task<ColourCalibration?> StatedToApplyAsync(ColourCalibration? stated, ImageMeta sensorMeta, ColourWhite? white = null,
        CancellationToken ct = default)
    {
        if (stated is not { Source: ColourCalibrationSource.Spcc, Applied: false } spcc)
        {
            return null;
        }
        return await ColourResponseAsync(sensorMeta, 3, ct) is ColourResponse.Unknown ? null : await AgainstWhiteAsync(spcc, white, sensorMeta, ct);
    }

    /// <summary>
    /// A stated balance brought to the white that is asked for, without a star being looked at again (<see cref="Tycho2ColorCalibration.WithWhite"/>).
    /// It comes back as it is where none is asked for, and where no curve describes the capture, so nothing can be said of another white.
    /// </summary>
    public static async Task<ColourCalibration> AgainstWhiteAsync(ColourCalibration stated, ColourWhite? white, ImageMeta sensorMeta, CancellationToken ct = default)
        => white is { } wanted && (await ChannelThroughputsAsync(3, sensorMeta, ct)).Throughputs is { } throughputs
            ? Tycho2ColorCalibration.WithWhite(stated, wanted, throughputs) ?? stated
            : stated;

    /// <summary>
    /// How a capture's camera and filter together see colour, read off its metadata alone: whether a balance fitted against star
    /// spectra can be made for it, and whether it may go into the pixels. Known before any solve, so a caller that needs a
    /// broadband balance can say why there is none without plate solving first.
    /// </summary>
    public static async Task<ColourResponse> ColourResponseAsync(ImageMeta sensorMeta, int channelCount, CancellationToken ct = default)
    {
        var (throughputs, lineSelective) = await ChannelThroughputsAsync(channelCount, sensorMeta, ct);
        return throughputs is null ? ColourResponse.Unknown : lineSelective ? ColourResponse.LineSelective : ColourResponse.Broadband;
    }

    /// <summary>
    /// Whether a colour capture's light came through a line-selective filter (<see cref="FilterCurveDatabase.IsLineSelective"/>
    /// over the system throughput SPCC integrates), the same answer a render and a solve read: a balance guessed from the sky of such a
    /// frame says nothing about colour. False for a capture no curve describes and for fewer than three channels.
    /// </summary>
    public static async Task<bool> IsLineSelectiveAsync(ImageMeta sensorMeta, int channelCount, CancellationToken ct = default)
        => await ColourResponseAsync(sensorMeta, channelCount, ct) is ColourResponse.LineSelective;

    /// <summary>
    /// Whether a colour capture NAMES a filter that passes broad bands, so its colours are its own and a palette for emission lines is out of
    /// place. False where it names none: such a capture is fitted as an unfiltered one, but a dual-band master whose header lost its filter
    /// looks the same, and a person who asks for the palette knows better.
    /// </summary>
    public static async Task<bool> NamesABroadbandFilterAsync(ImageMeta sensorMeta, int channelCount, CancellationToken ct = default)
        => sensorMeta.Filter.IdentityKey is { Length: > 0 } && await ColourResponseAsync(sensorMeta, channelCount, ct) is ColourResponse.Broadband;

    /// <summary>
    /// The system throughput (sensor QE x filter) and whether it is line-selective, for a colour frame; nothing for one of
    /// fewer than three channels. It answers TWO questions, which is why it is computed apart from the solve: it is what
    /// SPCC integrates its SEDs against, AND it says whether the light was line-selective, a property of the FRAME that chooses
    /// the white where nobody did and says whether a guess from the sky means anything.
    /// </summary>
    private static async Task<((FilterCurve R, FilterCurve G, FilterCurve B)? Throughputs, bool LineSelective)> ChannelThroughputsAsync(
        int channelCount, ImageMeta sensorMeta, CancellationToken ct)
    {
        if (channelCount < 3)
        {
            return (null, false);
        }
        if (!FilterCurveDatabase.IsLoaded)
        {
            await FilterCurveDatabase.LoadAsync(ct);
        }
        var throughputs = FilterCurveDatabase.BuildChannelThroughputs(sensorMeta);
        return (throughputs, throughputs is { } t && FilterCurveDatabase.IsLineSelective(t.R, t.G, t.B));
    }

    /// <summary>The solve behind <see cref="SolveWhiteBalanceAsync"/> and a render, on stats already hole-filled and
    /// rewrapped to a zero pedestal. All photometry, catalogue and sky sampling runs on <paramref name="stats"/>.</summary>
    private async Task<WhiteBalanceSolve> SolveWhiteBalanceCoreAsync(
        Image stats, WCS? wcs, (FilterCurve R, FilterCurve G, FilterCurve B)? throughputs, bool lineSelective, CancellationToken ct, Image? saturationMap = null)
    {
        ColourCalibration? calibration = null;
        SpccDiagnostics? spccDiagnostics = null;
        var white = White ?? (stats.ImageMeta.ColourCalibration is { Source: ColourCalibrationSource.Spcc } held ? held.White : ColourWhite.For(lineSelective));
        // Detect stars once (cap at 500 -- SPCC's photometry +
        // catalog match scales with detection count and the
        // brightest 500 give the same WB answer as 10k+).
        StarList? statsStars = null;
        try
        {
            statsStars = await stats.FindStarsAsync(channel: stats.ReferenceStarChannel, snrMin: 5f, maxStars: 500,
                minStars: 50, maxRetries: 0, cancellationToken: ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("  [WB] star detection failed: {Type}: {Msg}", ex.GetType().Name, ex.Message);
        }

        // Post-stack PSF summary on the master. Lets us spot when a
        // stacked output ends up with broader / more elongated stars
        // than the per-frame medians would suggest -- a tell for
        // residual registration drift or aggressive rejection cutting
        // into the best frames.
        if (statsStars is { Count: > 0 } detected)
        {
            var masterHfd = detected.MapReduceStarProperty(SampleKind.HFD, AggregationMethod.Median);
            var masterFwhm = detected.MapReduceStarProperty(SampleKind.FWHM, AggregationMethod.Median);
            var masterEcc = detected.MapReduceStarProperty(SampleKind.Ellipticity, AggregationMethod.Median);
            logger.LogInformation(
                "  [masterStats] N={N} hfd={Hfd:F2} fwhm={Fwhm:F2} ecc={Ecc:F3}",
                detected.Count, masterHfd, masterFwhm, masterEcc);
        }

        if (wcs is { } w && statsStars is { Count: >= 3 } && catalogDb is { } db)
        {
            var spccSw = Stopwatch.StartNew();
            try
            {
                // The filter curves are already loaded: ChannelThroughputsAsync runs for every colour frame
                // before this, and this block only runs for one.
                // Tycho-2 is what SPCC matches against, and nothing upstream of a bare
                // `image render` loads it -- the same reason CatalogPlateSolver self-inits at
                // the top of SolveImageAsync. Without this the matcher finds no catalog star
                // near any detection and the run reports "insufficient matches", which reads
                // like a hard field rather than an uninitialised database. InitDBAsync is
                // idempotent, so a caller that already loaded it pays nothing.
                await db.InitDBAsync(waitForTycho2BulkLoad: true, ct);
                if (throughputs is { } t)
                {
                    var spcc = Tycho2ColorCalibration.ComputeSpectrophotometricWhiteBalance(
                        stats, statsStars, w, db, t.R, t.G, t.B, whiteReference: Tycho2ColorCalibration.WhiteReference.Of(white),
                        logger: logger, saturationMap: saturationMap);
                    if (spcc is { } gains)
                    {
                        calibration = new ColourCalibration(gains.R, gains.G, gains.B, ColourCalibrationSource.Spcc) { White = white };
                        spccDiagnostics = new SpccDiagnostics(
                            gains.R, gains.G, gains.B,
                            gains.InitialMatches, gains.FinalMatches,
                            gains.Iterations,
                            gains.Funnel,
                            spccSw.Elapsed);
                        logger.LogInformation(
                            "  [SPCC] WB=({R:F3}, {G:F3}, {B:F3}), white is {White}, from {Final}/{Initial} Tycho-2 matches in {Iters} kappa-sigma iter(s) ({Ms} ms)",
                            gains.R, gains.G, gains.B, white.Words,
                            gains.FinalMatches, gains.InitialMatches, gains.Iterations,
                            spccSw.ElapsedMilliseconds);
                    }
                    else
                    {
                        logger.LogInformation("  [SPCC] insufficient matches; will try sky-bg fallback");
                    }
                }
                else
                {
                    logger.LogInformation("  [SPCC] no channel throughput for this sensor; will try sky-bg fallback");
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // A cancelled solve ends as cancelled: answered with the sky-background estimate, a caller would go on with it.
                logger.LogWarning("  [SPCC] failed: {Type}: {Msg}", ex.GetType().Name, ex.Message);
            }
        }

        // A balance the image states and that is still to be applied was measured from its stars when it had them: the rest of a frame whose
        // stars were taken out goes by it, never by its sky.
        if (calibration is null && stats.ImageMeta.ColourCalibration is { Source: ColourCalibrationSource.Spcc, Applied: false } stated)
        {
            calibration = throughputs is { } through && White is { } wanted ? Tycho2ColorCalibration.WithWhite(stated, wanted, through) ?? stated : stated;
            logger.LogInformation("  [WB] ({R:F3}, {G:F3}, {B:F3}), as the image states it, white is {White}", calibration.Value.R, calibration.Value.G,
                calibration.Value.B, calibration.Value.White.Words);
        }

        if (calibration is null && statsStars is { StarMask: { } mask })
        {
            var skyWb = StretchSolver.ComputeSkyBackgroundWB(stats, mask);
            if (skyWb is { } w2)
            {
                calibration = new ColourCalibration(w2.R, w2.G, w2.B, ColourCalibrationSource.SkyBackground);
                logger.LogInformation("  [skyBgWB] WB=({R:F3}, {G:F3}, {B:F3})", w2.R, w2.G, w2.B);
            }
        }

        return new WhiteBalanceSolve(calibration, spccDiagnostics, lineSelective);
    }

    /// <summary>
    /// Render <paramref name="master"/> to a high-key PLANETARY preview PNG. Unlike
    /// <see cref="RenderAsync"/> -- which is deep-sky (SPCC / sky-bg WB plus an MTF
    /// auto-stretch that targets a faint background and so blows a bright planetary disk
    /// out to white) -- this uses <see cref="Image.ComputePlanetaryStretchUniforms"/>: a
    /// gentle near-linear percentile black-point + common-scale stretch that keeps the disk
    /// in range and the sky colour-neutral. No catalogue / WCS / star detection (a planet
    /// has no field stars to solve), so it is also much faster.
    /// </summary>
    /// <param name="master">Integrated (optionally wavelet-sharpened) master. Not mutated.</param>
    /// <param name="outputPath">PNG path to write (16-bit per channel, sRGB cICP).</param>
    /// <param name="blackPercentile">Per-channel black point (fractional rank). See
    /// <see cref="Image.ComputePlanetaryStretchUniforms"/>.</param>
    /// <param name="whitePercentile">White point (fractional rank).</param>
    /// <param name="gamma">Midtones gamma; 1 = pure linear, &lt; 1 lifts the belts.</param>
    public async Task RenderPlanetaryAsync(
        Image master,
        string outputPath,
        double blackPercentile = 0.005,
        double whitePercentile = 0.999,
        double gamma = 0.75,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var (channelCount, width, height) = master.Shape;
        var uniforms = master.ComputePlanetaryStretchUniforms(blackPercentile, whitePercentile, gamma);

        // 16-bit per channel + sRGB cICP, mirroring RenderAsync's encode tail so the planetary
        // path produces the same well-formed PNG (no 8-bit banding on the smooth disk gradient).
        var rgba = new ushort[width * height * 4];
        master.RenderStretchedRgba16(uniforms, rgba);
        var png = PngWriter.EncodeRgba16(rgba, width, height, DisplayRasterExport.Png16Options(CicpChunk.Srgb));
        await File.WriteAllBytesAsync(outputPath, png, ct);

        logger.LogInformation("  [planetaryPreview] wrote {Path} ({Ms} ms, {Ch}ch {W}x{H}, gamma={Gamma:F2})",
            outputPath, sw.ElapsedMilliseconds, channelCount, width, height, gamma);
    }
}
