using System;
using System.CommandLine;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.Cli;

/// <summary>
/// <c>tianwen solve &lt;fits&gt;</c> -- plate-solve a single FITS file and
/// optionally export the detected stars (centroid + shape + photometry)
/// to CSV/JSON for use as test fixtures.
///
/// <para>Plate-solve goes through <see cref="IPlateSolverFactory"/> which
/// picks the highest-priority solver available (CatalogPlateSolver is
/// built-in and always works; ASTAP / Astrometry.net are external and
/// faster on the same input). Star detection is identical to what
/// <c>StackingPipeline</c> runs during registration, so exported star
/// lists are reproducible across the two paths.</para>
///
/// <para>The solve itself is <see cref="SolveOperation"/>'s routine, which a project's solve step runs too
/// (docs/architecture/workbench-operations.md): the verb builds the settings from its options, and its star list,
/// its exports and its annotated picture are its own.</para>
/// </summary>
internal sealed class SolveSubCommand(
    IConsoleHost consoleHost,
    IPlateSolverFactory plateSolverFactory,
    TianWen.Lib.Astrometry.Catalogs.ICelestialObjectDB catalogDb)
{
    /// <summary>Solver scale-tolerance default (matches the internal
    /// <see cref="IPlateSolver"/> constant). +/- 3 % of the supplied
    /// pixel scale is a good blind-solve sweet spot.</summary>
    private const float DefaultRange = SolveOperation.DefaultRange;

    private readonly SolveOperation _solve = new(plateSolverFactory);

    public Command Build()
    {
        var fitsArg = new Argument<string>("fits")
        {
            Description = "Image to plate-solve: FITS, or any format the image reader takes (PNG, JPEG, TIFF, ...).",
        };

        // Three equivalent ways to supply the pixel scale:
        //   --scale <arcsec/px>   direct (default "auto" reads FITS headers)
        //   --focus-length <mm> + --pixel-size <um>   computed via 206.265 * px / fl
        // If more than one is supplied we reject; if only one of FL/PS is set we reject.
        var scaleOpt = new Option<string>("--scale")
        {
            Description = "Pixel scale in arcsec/px. 'auto' (default) reads PIXSIZE + FOCALLEN from the FITS header. Override with a literal number when the headers are missing or wrong.",
            DefaultValueFactory = _ => "auto",
        };
        var focusLengthOpt = new Option<double?>("--focus-length", "--fl")
        {
            Description = "Telescope focal length in millimetres. Combined with --pixel-size to derive scale (arcsec/px = 206.265 * pixel_size_um / focal_length_mm). Mutually exclusive with --scale.",
        };
        var pixelSizeOpt = new Option<double?>("--pixel-size", "--px")
        {
            Description = "Sensor pixel size in micrometres. Combined with --focus-length to derive scale. Mutually exclusive with --scale.",
        };

        var searchOriginOpt = new Option<string?>("--search-origin")
        {
            Description = "Initial WCS hint as '<ra-hours>,<dec-deg>' (e.g. '11.196,-61.35'). Narrows the search dramatically when present. Falls back to a blind solve when unset.",
        };
        var searchRadiusOpt = new Option<double>("--search-radius")
        {
            Description = "Search radius in degrees around --search-origin. Ignored unless --search-origin is set.",
            DefaultValueFactory = _ => SolveOperation.DefaultSearchRadius,
        };
        var rangeOpt = new Option<float>("--range")
        {
            Description = "Scale-tolerance fraction passed to the solver (default 0.03 = +/- 3 %).",
            DefaultValueFactory = _ => DefaultRange,
        };

        var snrMinOpt = new Option<float>("--snr-min")
        {
            Description = "Star-detection SNR floor (passed through to FindStarsAsync).",
            DefaultValueFactory = _ => 5f,
        };
        var minStarsOpt = new Option<int>("--min-stars")
        {
            Description = "Retry threshold for star detection - forces a second pass at lower SNR when the first pass returns fewer than this.",
            DefaultValueFactory = _ => 100,
        };
        var maxStarsOpt = new Option<int>("--max-stars")
        {
            Description = "Cap on the detected-star count returned for export. Solver still uses internal limits independently.",
            DefaultValueFactory = _ => 5000,
        };

        var exportStarsOpt = new Option<string?>("--export-stars")
        {
            Description = "Path to write detected stars to. Format selected by --export-format. Columns: x, y, ra_deg, dec_deg (filled only when solve succeeds), hfd, fwhm, ecc, flux, snr.",
        };
        var exportFormatOpt = new Option<string>("--export-format")
        {
            Description = "Output format for --export-stars: 'csv' (default) or 'json'.",
            DefaultValueFactory = _ => "csv",
        };

        var exportGaiaOpt = new Option<string?>("--export-gaia")
        {
            Description = "Path to write the Gaia stars of the solved frame to, as CSV: x, y, ra_deg, dec_deg, mag. They are read from the star database an installed ASTAP keeps (no download); the folder TIANWEN_ASTAP_FOLDER names is looked in first. Needs a successful solve.",
        };
        var gaiaMaxMagOpt = new Option<float>("--gaia-max-mag")
        {
            Description = "With --export-gaia: the faintest magnitude to write. The database itself is cut at its density cap, which the command reports where a frame runs into it.",
            DefaultValueFactory = _ => 99f,
        };

        var updateFitsOpt = new Option<bool>("--update-fits")
        {
            Description = "Write the solved WCS back into the input FITS file in place. Default off (read-only).",
        };

        var outputOpt = new Option<string?>("--output", "-o")
        {
            Description = "Write the image with the solved WCS to this FITS file (a name without a FITS ending gets .fits), and leave the input as it is. The map sidecars beside the input (coverage, rejection, saturation, standard error) are written beside the file too, and any left beside it from an earlier file are removed. The input's own path is refused; --update-fits writes the input. Needs a successful solve.",
        };

        var annotateOpt = new Option<string?>("--annotate")
        {
            Description = "Write a plate-solve verification PNG to this path. Overlays detected stars (green circles), nearest Tycho-2 projections (red crosses), and residual lines (green<=tolerance, yellow<=3x, red>3x). Makes the tol-miss pattern visible at a glance - if lines all point one direction it's a global offset, fan out it's distortion. Requires a successful solve.",
        };
        var annotateSearchRadiusOpt = new Option<float>("--annotate-search-arcsec")
        {
            Description = "Maximum distance (arcsec) the annotator searches for a nearest catalog candidate per detected star. Set above the match tolerance so misses are still visible. Default 60.",
            DefaultValueFactory = _ => 60f,
        };

        var solveCommand = new Command("solve", "Plate-solve a FITS file and optionally export detected stars.")
        {
            Arguments = { fitsArg },
            Options =
            {
                scaleOpt, focusLengthOpt, pixelSizeOpt,
                searchOriginOpt, searchRadiusOpt, rangeOpt,
                snrMinOpt, minStarsOpt, maxStarsOpt,
                exportStarsOpt, exportFormatOpt,
                exportGaiaOpt, gaiaMaxMagOpt,
                updateFitsOpt, outputOpt,
                annotateOpt, annotateSearchRadiusOpt,
            },
        };
        solveCommand.SetAction(async (parseResult, ct) =>
        {
            var fitsPath = parseResult.Required(fitsArg);
            if (!File.Exists(fitsPath))
            {
                consoleHost.WriteError($"Image file not found: {fitsPath}");
                return 1;
            }

            var scale = parseResult.GetValue(scaleOpt) ?? "auto";
            var fl = parseResult.GetValue(focusLengthOpt);
            var px = parseResult.GetValue(pixelSizeOpt);
            var scaleResult = ResolveScale(scale, fl, px);
            if (scaleResult.Error is { } scaleError)
            {
                consoleHost.WriteError(scaleError);
                return 1;
            }

            var exportPath = parseResult.GetValue(exportStarsOpt);
            var exportFormat = parseResult.GetValue(exportFormatOpt) ?? "csv";
            if (exportPath is not null && exportFormat is not ("csv" or "json"))
            {
                consoleHost.WriteError($"--export-format must be 'csv' or 'json', got '{exportFormat}'");
                return 1;
            }

            WCS? searchOrigin = null;
            if (parseResult.GetValue(searchOriginOpt) is { } originStr)
            {
                if (TryParseSearchOrigin(originStr, out var wcs) is not null)
                {
                    searchOrigin = wcs;
                }
                else
                {
                    consoleHost.WriteError($"--search-origin must be '<ra-hours>,<dec-deg>' (e.g. '11.196,-61.35'), got '{originStr}'");
                    return 1;
                }
            }

            // Any image the codecs read, not FITS alone: a PoleMaster saves PNG, and the solver works on pixels. Only a
            // FITS file can be solved by path (the external solvers) or have the solution written back.
            var isFits = Image.IsFitsPath(fitsPath);
            if (!isFits && parseResult.GetValue(updateFitsOpt))
            {
                consoleHost.WriteError($"--update-fits needs a FITS file, got {Path.GetFileName(fitsPath)}");
                return 1;
            }

            // What the solve is asked, as the operation takes it. It refuses what cannot be a solve (a scale of 0, a
            // place off the sky) before anything is read.
            var settings = new SolveSettings
            {
                Scale = scaleResult.Scale,
                Range = parseResult.GetValue(rangeOpt),
                SearchRa = searchOrigin?.CenterRA,
                SearchDec = searchOrigin?.CenterDec,
                SearchRadius = parseResult.GetValue(searchRadiusOpt),
            };
            if (_solve.Refusal(settings) is { } refused)
            {
                consoleHost.WriteError($"[solve] {refused}");
                return 1;
            }

            // -o leaves the input as it is, so it cannot name it: --update-fits is the flag that writes the input.
            var output = parseResult.GetValue(outputOpt);
            if (output is not null && string.IsNullOrWhiteSpace(Path.GetFileName(output)))
            {
                consoleHost.WriteError("[solve] -o needs the path of the file to write");
                return 1;
            }

            // A name that says the file is compressed is kept, since the writer compresses by it.
            var outputPath = output is null || Image.IsFitsPath(output) ? output : Image.FitsOutputPath(output);
            if (outputPath is not null && IsSameFile(fitsPath, outputPath))
            {
                consoleHost.WriteError("[solve] -o names the input, which it leaves as it is; use --update-fits to write the solution into it");
                return 1;
            }

            if (!Image.TryReadImageFile(fitsPath, out var image, out var existingWcs))
            {
                consoleHost.WriteError($"Failed to read image file: {fitsPath}");
                return 1;
            }

            // Star detection on channel 0 (Bayer raw / debayered first channel).
            // The full-pipeline registration also defaults to channel 0; staying
            // consistent so exported lists match what stacking sees.
            var snrMin = parseResult.GetValue(snrMinOpt);
            var minStars = parseResult.GetValue(minStarsOpt);
            var maxStars = parseResult.GetValue(maxStarsOpt);
            var stars = await image.FindStarsAsync(channel: image.ReferenceStarChannel, snrMin: snrMin, maxStars: maxStars, minStars: minStars, cancellationToken: ct);
            consoleHost.WriteScrollable($"[detect] {stars.Count} stars (snr>={snrMin}, max={maxStars})");

            var (width, height) = (image.Width, image.Height);

            // The solve is the operation's routine: it builds the ImageDim hint ("auto" lets the solver fall back to
            // FITS header reads; an explicit scale overrides), prints the scale line and the solution line, and solves
            // by path where the image is a FITS file.
            var (result, failure) = await _solve.SolveAsync(settings, image, isFits ? fitsPath : null, line => consoleHost.WriteScrollable(line), ct);
            if (failure is not null)
            {
                consoleHost.WriteError(failure);
            }

            // A solved image that cannot be written is said, not thrown, and ends a solved run with 3 as a failed
            // export does.
            var outputFailed = false;
            if (result.Solution is { } solvedWcs)
            {
                if (parseResult.GetValue(updateFitsOpt))
                {
                    // Re-encode the image with the new WCS embedded. Existing
                    // headers are preserved; only WCS keywords get updated.
                    SolveOperation.WriteSolved(image, solvedWcs, fitsPath, fitsPath);
                    consoleHost.WriteScrollable($"[solve] wrote WCS to {fitsPath}");
                }

                if (outputPath is not null)
                {
                    // The same re-encoding into a file of its own, which is how a project's solve step is done from a
                    // terminal: the input is never written.
                    try
                    {
                        SolveOperation.WriteSolved(image, solvedWcs, outputPath, isFits ? fitsPath : null);
                        consoleHost.WriteScrollable($"[solve] wrote the solved image to {outputPath}");
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
                    {
                        consoleHost.WriteError($"[solve] {e.Message}");
                        outputFailed = true;
                    }
                }

                if (parseResult.GetValue(annotateOpt) is { } annotPath)
                {
                    // Catalog DB init is idempotent + cached; first call here pays the
                    // ~270 ms Tycho-2 bulk-decode if the solver hasn't already triggered it.
                    await catalogDb.InitDBAsync(waitForTycho2BulkLoad: true, ct);
                    var annotSearchArcsec = parseResult.GetValue(annotateSearchRadiusOpt);
                    await TianWen.Lib.Astrometry.PlateSolve.PlateSolveAnnotator.RenderAnnotatedAsync(
                        image, solvedWcs, stars, catalogDb, annotPath,
                        matchRadiusArcsec: 5f,
                        searchRadiusArcsec: annotSearchArcsec,
                        ct: ct);
                    consoleHost.WriteScrollable($"[annotate] {stars.Count} stars overlaid -> {annotPath}");
                }
            }
            else
            {
                consoleHost.WriteScrollable("[solve] no solution");
            }

            // A path that cannot be written, or is no path at all, is said, not thrown, and ends a solved run with 3 as a
            // failed Gaia export does.
            var exportFailed = false;
            if (exportPath is not null)
            {
                try
                {
                    await ExportStarsAsync(stars, result.Solution, exportPath, exportFormat, ct);
                    consoleHost.WriteScrollable($"[export] {stars.Count} stars -> {exportPath}");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    consoleHost.WriteError($"[export] {e.Message}");
                    exportFailed = true;
                }
            }

            // The Gaia export is an extra: whatever stops it is reported and ends the run with 3, after --export-stars is written.
            var gaiaFailed = false;
            if (parseResult.GetValue(exportGaiaOpt) is { } gaiaPath && result.Solution is { } gaiaWcs)
            {
                try
                {
                    if (AstapStarDatabase.FindInstalled() is not { } database)
                    {
                        consoleHost.WriteError($"[gaia] no ASTAP star database found in {string.Join(", ", AstapStarDatabase.InstallFolders())}; install one with ASTAP or name its folder in {AstapStarDatabase.FolderVariable}");
                        gaiaFailed = true;
                    }
                    else if (await database.ReadFrameAsync(gaiaWcs, width, height, parseResult.GetValue(gaiaMaxMagOpt), ct) is not { } gaia)
                    {
                        consoleHost.WriteError("[gaia] the solution does not place the frame on the sky");
                        gaiaFailed = true;
                    }
                    else
                    {
                        await ExportGaiaAsync(gaia, gaiaPath, ct);
                        consoleHost.WriteScrollable($"[gaia] {gaia.Stars.Length} stars -> {gaiaPath} ({database.Name} in {database.Folder}: {database.Description})");
                        consoleHost.WriteScrollable(gaia.Field.DensityLimited
                            ? $"[gaia] the database is at its density cap here ({gaia.Field.StarsInCone} stars in {gaia.Field.AreaSquareDegrees:F2} square degrees): its faintest star here is magnitude {gaia.Field.FaintestMagnitude:F1}, fainter stars are missing, and where the field is densest the cut is brighter"
                            : $"[gaia] faintest magnitude in the field {gaia.Field.FaintestMagnitude:F1}; the database is under its density cap here");
                    }
                }
                catch (Exception e) when (e is NotSupportedException or InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    consoleHost.WriteError($"[gaia] {e.Message}");
                    gaiaFailed = true;
                }
            }

            return ExitCode(result.Solution is not null, gaiaFailed || exportFailed || outputFailed);
        });
        return solveCommand;
    }

    /// <summary>Whether two paths name the same file (compared by full path; a case-only difference counts as the same
    /// on a case-insensitive file system).</summary>
    internal static bool IsSameFile(string a, string b) => TianWen.Lib.Imaging.Stacking.MasterCrop.IsSameFile(a, b);

    /// <summary>The code a solve ends with. No solution is the run's first answer and keeps its code, 2, whatever an
    /// export did; 3 is a solved run of which an export (or the <c>-o</c> image) failed; 0 a solved run with every
    /// export written.</summary>
    internal static int ExitCode(bool solved, bool anExportFailed) => !solved ? 2 : anExportFailed ? 3 : 0;

    // -------------------------------------------------------------------- helpers

    /// <summary>
    /// Resolves the pixel-scale specification to either an explicit number
    /// (arcsec/px) or null (auto -- let the solver read from FITS). Validates
    /// mutual exclusion between --scale and the --focus-length + --pixel-size
    /// pair.
    /// </summary>
    private static (double? Scale, string? Error) ResolveScale(string scaleArg, double? focusLengthMm, double? pixelSizeUm)
    {
        var hasFl = focusLengthMm.HasValue;
        var hasPx = pixelSizeUm.HasValue;
        var hasExplicitScale = !string.Equals(scaleArg, "auto", StringComparison.OrdinalIgnoreCase);

        if (hasExplicitScale && (hasFl || hasPx))
        {
            return (null, "--scale is mutually exclusive with --focus-length / --pixel-size; use one or the other.");
        }
        if (hasFl != hasPx)
        {
            return (null, "--focus-length and --pixel-size must be set together; supplied one without the other.");
        }
        if (focusLengthMm is { } focalMm && pixelSizeUm is { } pixelUm)
        {
            // arcsec per pixel = 206.265 * pixel_size_um / focal_length_mm
            var scale = 206.265 * pixelUm / focalMm;
            return (scale, null);
        }
        if (hasExplicitScale)
        {
            if (!double.TryParse(scaleArg, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
            {
                return (null, $"--scale must be 'auto' or a positive number (arcsec/px), got '{scaleArg}'");
            }
            return (parsed, null);
        }
        // auto -- let the solver read from FITS
        return (null, null);
    }

    /// <summary>
    /// Writes the Gaia stars of a solved frame to <paramref name="path"/> as CSV: pixel position, sky position (degrees)
    /// and magnitude.
    /// </summary>
    private static async Task ExportGaiaAsync(AstapFrameStars gaia, string path, CancellationToken ct)
    {
        var inv = CultureInfo.InvariantCulture;
        var text = new StringBuilder("x,y,ra_deg,dec_deg,mag\n");
        foreach (var (star, x, y) in gaia.Stars)
        {
            text.Append(x.ToString("F3", inv)).Append(',').Append(y.ToString("F3", inv)).Append(',')
                .Append((star.RA * 15).ToString("F7", inv)).Append(',').Append(star.Dec.ToString("F7", inv)).Append(',')
                .Append(star.Magnitude.ToString("F1", inv)).Append('\n');
        }
        await File.WriteAllTextAsync(path, text.ToString(), ct);
    }

    /// <summary>
    /// Parses an "<ra-hours>,<dec-deg>" hint into a sparse WCS struct that
    /// carries only RA/Dec for the search-origin pass. The solver uses these
    /// fields to narrow its candidate space; CD-matrix entries stay zero
    /// because the solve itself produces those.
    /// </summary>
    private static WCS? TryParseSearchOrigin(string text, out WCS wcs)
    {
        wcs = default;
        var parts = text.Split(',');
        if (parts.Length != 2) return null;
        if (!double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ra)) return null;
        if (!double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dec)) return null;
        wcs = new WCS(ra, dec);
        return wcs;
    }

    /// <summary>
    /// Writes the detected star list to <paramref name="path"/> in the
    /// requested format. RA/Dec columns are filled only when
    /// <paramref name="wcs"/> is non-null and the projection round-trips
    /// cleanly; otherwise they're written as empty (CSV) or null (JSON).
    /// </summary>
    private static async Task ExportStarsAsync(StarList stars, WCS? wcs, string path, string format, CancellationToken ct)
    {
        // Hand-rolled writers (CSV + JSON) so the CLI's AOT publish stays warning-free --
        // System.Text.Json's reflection-based serializer trips IL2026/IL3050 against
        // anonymous types. Schema is tiny and stable enough that a string builder
        // beats wiring a JsonSerializerContext for one record shape.
        var inv = CultureInfo.InvariantCulture;
        var isJson = string.Equals(format, "json", StringComparison.OrdinalIgnoreCase);

        await using var writer = new StreamWriter(path);
        if (isJson)
        {
            await writer.WriteAsync('[');
        }
        else
        {
            await writer.WriteLineAsync("x,y,ra_deg,dec_deg,hfd,fwhm,ecc,flux,snr");
        }

        var first = true;
        var sb = new StringBuilder(256);
        foreach (var star in stars)
        {
            ct.ThrowIfCancellationRequested();
            // PixelToSky returns RA in HOURS; export RA in degrees to match
            // standard catalog conventions (and the ra_deg column name). The centroid is already in
            // the frame the WCS answers in; there is nothing to add to it.
            var sky = wcs?.PixelToSky(star.XCentroid, star.YCentroid);
            var raDeg = sky is { } s1 ? (double?)(s1.RA * 15.0) : null;
            var decDeg = sky?.Dec;

            sb.Clear();
            if (isJson)
            {
                if (!first) sb.Append(',');
                sb.Append("{\"x\":").Append(star.XCentroid.ToString("G7", inv))
                    .Append(",\"y\":").Append(star.YCentroid.ToString("G7", inv))
                    .Append(",\"ra_deg\":").Append(raDeg is { } r ? r.ToString("G9", inv) : "null")
                    .Append(",\"dec_deg\":").Append(decDeg is { } d ? d.ToString("G9", inv) : "null")
                    .Append(",\"hfd\":").Append(star.HFD.ToString("G4", inv))
                    .Append(",\"fwhm\":").Append(star.StarFWHM.ToString("G4", inv))
                    .Append(",\"ecc\":").Append(star.Ellipticity.ToString("G4", inv))
                    .Append(",\"flux\":").Append(star.Flux.ToString("G6", inv))
                    .Append(",\"snr\":").Append(star.SNR.ToString("G4", inv))
                    .Append('}');
            }
            else
            {
                sb.Append(star.XCentroid.ToString("G7", inv))
                    .Append(',').Append(star.YCentroid.ToString("G7", inv))
                    .Append(',').Append(raDeg is { } r ? r.ToString("G9", inv) : string.Empty)
                    .Append(',').Append(decDeg is { } d ? d.ToString("G9", inv) : string.Empty)
                    .Append(',').Append(star.HFD.ToString("G4", inv))
                    .Append(',').Append(star.StarFWHM.ToString("G4", inv))
                    .Append(',').Append(star.Ellipticity.ToString("G4", inv))
                    .Append(',').Append(star.Flux.ToString("G6", inv))
                    .Append(',').Append(star.SNR.ToString("G4", inv));
            }
            await writer.WriteAsync(sb);
            if (!isJson) await writer.WriteLineAsync();
            first = false;
        }
        if (isJson) await writer.WriteAsync(']');
    }
}
