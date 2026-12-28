using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.CommandLine;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using TianWen.AI.Imaging;
using TianWen.Lib;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Degradation;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.IO;
using TianWen.UI.Abstractions;

namespace TianWen.Cli;

/// <summary>
/// <c>tianwen dataset build</c> -- training-dataset builder (docs/plans/ai-denoise-deconv.md §2.4).
/// CLI contract: NO machine specifics; archive roots and the output dir are required parameters
/// with fail-fast validation; behavioural knobs carry portable defaults only.
/// </summary>
internal sealed partial class DatasetSubCommand(IConsoleHost consoleHost, IPlateSolverFactory? plateSolverFactory = null, ILogger<DatasetSubCommand>? logger = null,
    TianWen.Lib.Astrometry.Catalogs.ICelestialObjectDB? objectDb = null)
{
    public Command Build()
    {
        var archiveRootOpt = new Option<string[]>("--archive-root")
        {
            Description = "Archive root scanned recursively for raw lights + calibration (repeatable; " +
                          "pass the canonical root first; it wins deduplication ties).",
            Required = true,
            AllowMultipleArgumentsPerToken = true,
        };
        var outOpt = new Option<string>("--out", "-o")
        {
            Description = "Output root for tiles/, manifest.jsonl, masters/ cache and stats/ (created if missing).",
            Required = true,
        };
        var minExposureOpt = new Option<double>("--min-exposure")
        {
            Description = "Minimum light exposure in seconds (shorter = planetary/lucky bursts, excluded).",
            DefaultValueFactory = _ => 10d,
        };
        var maxExposureOpt = new Option<double?>("--max-exposure")
        {
            Description = "Maximum light exposure in seconds; omit for no limit. Live stacks are not an " +
                          "exposure question: the scan knows them by their headers and drops them anyway.",
        };
        var excludeInstrumeOpt = new Option<string>("--exclude-instrume")
        {
            Description = "Case-insensitive wildcard on INSTRUME; matching frames are excluded " +
                          "(synthetic frames poison the noise model).",
            DefaultValueFactory = _ => "*simulator*",
        };
        var excludeObjectOpt = new Option<string>("--exclude-object")
        {
            Description = "Case-insensitive wildcard on OBJECT; matching lights are excluded " +
                          "(sessions are grouped by target, so e.g. '*vela*' drops one pointing " +
                          "cleanly even when it shares a dated LIGHT folder). Empty = no exclusion.",
            DefaultValueFactory = _ => "",
        };
        var parametersOpt = new Option<string>("--parameters")
        {
            Description = "Path to dataset-parameters.json, the dataset's STANDING decisions (held-out " +
                          "sessions and excluded sessions, each with its reason; extra path exclusions). " +
                          "An excluded session is in neither the training nor the test set, and only " +
                          "this file can exclude one. Defaults to that name " +
                          "in the working directory; a missing file is not an error. Command-line " +
                          "options WIN over the file, so a one-off run needs no edit to it.",
            DefaultValueFactory = _ => DatasetParameters.FileName,
        };

        var holdOutOpt = new Option<string[]>("--hold-out-session")
        {
            Description = "Session id(s) FORCED into the held-out test split whatever their hash " +
                          "bucket says (repeatable). For a session that must never TRAIN but is worth " +
                          "keeping as a test fixture, e.g. a night whose field rotation leaves the " +
                          "stacked canvas mostly partial coverage: useless to learn from, and exactly " +
                          "what the auto-crop and gradient remover have to survive. Forces INTO test " +
                          "only, so it can never move another session between train and test.",
            AllowMultipleArgumentsPerToken = true,
        };

        var splitFromOpt = new Option<string?>("--split-from")
        {
            Description = "A store whose train/test split this bake keeps: a session it knew stays in its set " +
                          "(matched by id, or by its id before it gained a FILTER card), a new one takes its " +
                          "hash. Defaults to the output store itself; name the old store when baking a fresh one.",
        };
        var rebuildSessionOpt = new Option<string[]>("--rebuild-session")
        {
            Description = "Case-insensitive wildcard(s) on the session id (repeatable): with --resume, a " +
                          "matching session is rebuilt even when its inputs and recipe are unchanged, and " +
                          "every other session resumes. For a fix that reaches only some sessions, e.g. a " +
                          "solver that now places a field it refused. A pattern matching no session is " +
                          "reported, never silently ignored.",
            AllowMultipleArgumentsPerToken = true,
        };

        var sessionOpt = new Option<string[]>("--session")
        {
            Description = "Case-insensitive wildcard(s) on the session id (repeatable): build ONLY matching sessions. " +
                          "For a store of a few named sessions from the same roots, so calibration resolves as it does " +
                          "in a full bake; the pinned split is still written over every session the archive holds. A " +
                          "pattern matching no session is reported.",
            AllowMultipleArgumentsPerToken = true,
        };

        var excludePathOpt = new Option<string[]>("--exclude-path")
        {
            Description = "Case-insensitive wildcard(s) matched against each PATH SEGMENT; a frame " +
                          "under a matching directory is excluded (repeatable). Appended to the " +
                          "built-in processed-data exclusions. Use for deliberately-bad or " +
                          "processed folders, e.g. '*BAD LIGHT*'.",
            AllowMultipleArgumentsPerToken = true,
        };
        var minSubsOpt = new Option<int>("--min-subs")
        {
            Description = "Sessions with fewer gated lights are skipped.",
            DefaultValueFactory = _ => 10,
        };
        var tileSizeOpt = new Option<int>("--tile-size")
        {
            Description = "Tile edge length in pixels; must match the inference tiling contract.",
            DefaultValueFactory = _ => 256,
        };
        var cellsOpt = new Option<int>("--cells-per-session")
        {
            Description = "Upper bound of sampled grid cells per session (structure-biased).",
            DefaultValueFactory = _ => 300,
        };
        var subsPerCellOpt = new Option<int>("--subs-per-cell")
        {
            Description = "Sub tiles exported per sampled cell (any two form a Noise2Noise pair).",
            DefaultValueFactory = _ => 8,
        };
        var testFractionOpt = new Option<double>("--test-fraction")
        {
            Description = "Fraction of sessions held out as the pinned TEST split (by session, never by tile).",
            DefaultValueFactory = _ => 0.15d,
        };
        var requireDarkOpt = new Option<bool>("--require-dark")
        {
            Description = "Skip any session that resolves no master dark (instead of registering it " +
                          "uncalibrated). An uncalibrated N2N pair shares the sensor's fixed-pattern " +
                          "dark signal, so it is not a valid training sample; use this to drop e.g. a " +
                          "camera whose dark library is missing from the archive.",
        };
        var requireGainMatchOpt = new Option<bool>("--require-gain-match")
        {
            Description = "Reject a dark whose gain is known and differs from the lights (not just " +
                          "score-penalise it). The fixed-pattern amplitude a dark subtracts is gain-" +
                          "dependent, so a wrong-gain dark mis-scales it. Pairs with --require-dark to " +
                          "skip a session left with no same-gain dark. Unknown gain stays a wildcard; " +
                          "flats are unaffected. ON by default; pass '--require-gain-match false' to " +
                          "deliberately accept wrong-gain darks.",
            DefaultValueFactory = _ => true,
        };
        var maxDarkDeltaTOpt = new Option<double?>("--max-dark-delta-t")
        {
            Description = "Reject a dark whose sensor temperature is known and further than this many " +
                          "degrees C from the lights (not just score-penalise it). Dark current roughly " +
                          "doubles per 6 C, so a dark far off temperature under-subtracts badly and the " +
                          "residual fixed pattern stays correlated between the two subs of an N2N pair. " +
                          "Without this, temperature only weights the score, so a lone badly-mismatched " +
                          "dark still wins and the session is recorded as calibrated. Pairs with " +
                          "--require-dark to skip a session left with none. Unknown temperature stays a " +
                          "wildcard. Omit for no limit (the right value depends on the sensor).",
        };
        var hotPixelSigmaOpt = new Option<float>("--hot-pixel-sigma")
        {
            Description = "Bad-pixel masking sigma, one knob for both producers (their UNION is the " +
                          "shipped mask), matching the stacker's flag of the same name. It is the " +
                          "per-frame outlier sigma of the session-derived registration map (built " +
                          "whenever the session's own dither lets it be; flags defects at the " +
                          "lights' own exposure/gain/temperature, no dark needed) AND the STARTING " +
                          "CEILING for the dark-derived map, whose detector walks it DOWN to a defect " +
                          "budget -- so raising it does not tighten the dark mask the way it reads; " +
                          "sigma multiplies a quantized MAD and is not portable between darks of the " +
                          "same sensor at different gains. Pass 0 to disable masking entirely, which " +
                          "is how to run the mask-on vs mask-off control: comparing a bake against an " +
                          "EARLIER bake cannot attribute a change to the mask, because every other " +
                          "commit in between moved too. Every session can show a difference: a " +
                          "BayerDrizzle leaves the flagged pixels out of its deposit, and a " +
                          "rejection-integrated master has them repaired in each sub before the " +
                          "demosaic. Default 8.",
            DefaultValueFactory = _ => 8f,
        };
        var warpInterpolationOpt = new Option<WarpInterpolation>("--warp-interpolation")
        {
            Description = "Resampling kernel that places each sub on the session canvas, the same choice " +
                          "'tianwen stack' offers. Lanczos3Clamped (the default since 7.1) keeps a 2 px star's " +
                          "width and bounds the ring a debayered plane draws; Lanczos3 is unclamped; Bilinear is " +
                          "every store baked before 7.1 and costs about a pixel of FWHM in quadrature at 2 px " +
                          "seeing. A store's kernel is in its bake-provenance.json.",
            DefaultValueFactory = _ => WarpInterpolation.Lanczos3Clamped,
        };
        var drizzleMinFramesOpt = new Option<int>("--drizzle-min-frames")
        {
            Description = $"Fewest registered subs a colour session with a matched dark is Bayer-drizzled from (default {DrizzleStrategy.AutoSelectMinFrameCount}, " +
                          "the stacker's); under it the session is demosaiced and warped, so its tiles hold interpolated values. " +
                          "Lower it where the sessions dither: no hole in red or blue was found from 13 subs up (#1996). A drizzled " +
                          "half-master needs as many subs, and 20 at least.",
            DefaultValueFactory = _ => DrizzleStrategy.AutoSelectMinFrameCount,
        };
        var debayerOpt = new Option<DebayerAlgorithm>("--debayer")
        {
            Description = "The demosaic a colour session is measured and warped by when it is not Bayer-drizzled. VNG (the default, " +
                          "as every store so far) widens a small star's red and blue by about a fifth against green, a purple rim " +
                          "round it in the master; MHCHeld stays near the photosites (#2787). AHD is what 'tianwen stack' takes. " +
                          "VNG, AHD, MHC or MHCHeld. A store baked without the option keeps its sessions' keys.",
            DefaultValueFactory = _ => DebayerAlgorithm.VNG,
        };
        var softwareOpt = new Option<string>("--software")
        {
            Description = "Case-insensitive wildcard on SWCREATE; only LIGHTS authored by matching " +
                          "software are kept (e.g. '*N.I.N.A.*' to exclude SharpCap planetary/EAA " +
                          "captures). Applies to lights only; calibration frames resolve regardless " +
                          "of authoring tool. Empty = no filter.",
            DefaultValueFactory = _ => "",
        };
        var discoverOnlyOpt = new Option<bool>("--discover-only")
        {
            Description = "Stop after session discovery and print the inventory (no tiles written).",
        };
        var fillMissingPsfOpt = new Option<bool>("--fill-missing-psf")
        {
            Description = "Re-measure PSF/noise stats for sessions whose tiles are already exported " +
                          "but which have no record in stats/psf-sessions.jsonl, so the report covers " +
                          "them. Leaves their tiles untouched, but for a session that an older recipe " +
                          "made: that one is stacked and exported again whole, its old tiles removed " +
                          "first. Costs a full re-registration per " +
                          "session (the profile is measured on the session master), which is why a " +
                          "plain --resume reports them as missing instead of doing this by default. " +
                          "A session that already has a record is skipped; to re-measure those, " +
                          "use --force-psf.",
        };
        var forcePsfOpt = new Option<bool>("--force-psf")
        {
            Description = "Re-measure PSF/noise stats for EVERY exported session, replacing records " +
                          "that already exist. Tiles are left untouched, but for a session of an older " +
                          "recipe with no retained master or no record yet: that one is stacked and " +
                          "exported again whole, its old tiles removed first. Unlike --fill-missing-psf, which " +
                          "only fills gaps and is therefore cheap and idempotent, this is what an " +
                          "estimator change needs: the records that are wrong are exactly the ones " +
                          "that already exist. Reads the RETAINED session master where one is on " +
                          "disk, which is the normal case and costs minutes; it only falls back to " +
                          "a full re-registration per session for masters that were never retained. " +
                          "Still never implied. The store is last-wins by session id, so the " +
                          "superseded records stay in the file and remain readable for comparison. " +
                          "Use with --resume and the SAME roots and gates as the original run.",
        };
        var remeasureSubsOpt = new Option<bool>("--remeasure-subs")
        {
            Description = "Re-run the MEASURE stage alone for every exported session that has a " +
                          "record, rewriting its per-sub widths and giving each sub an identity " +
                          "(file, epoch, computed air mass, header AIRMASS) the older records lack; " +
                          "the master-derived fields are carried over unchanged. About two minutes " +
                          "a session against ten for the re-registration --force-psf falls back to. " +
                          "The subs described are the quality gate's survivors, and the record says " +
                          "so. Not combinable with --force-psf: run that as a second pass. Use with " +
                          "--resume and the SAME roots and gates as the original run.",
        };
        var siteOpt = new Option<string?>("--site")
        {
            Description = "Observing site as 'lat,lon' in decimal degrees, used ONLY for a light whose header " +
                          "has no SITELAT/SITELONG (SharpCap writes none): the per-sub air mass is computed " +
                          "from it and the record says so (SubSiteFromFallback). A header site is never " +
                          "overridden. Default: such subs keep NaN.",
        };
        var resumeOpt = new Option<bool>("--resume")
        {
            Description = "Continue a stopped run, or bring a finished one up to date: a session is skipped " +
                          "when its tiles are still on disk AND the session ledger (stats/sessions.jsonl) says it " +
                          "was built from the same inputs and recipe -- every light's path, size and mtime, the " +
                          "calibration library, the output-shaping options, a recipe version that is still kept -- and its " +
                          "retained master carries the plane the recipe now writes. So a session of " +
                          // The numbers are the ledger's own, so a merge that moves the recipe cannot leave them behind.
                          $"recipes {DatasetSessionLedger.OldestKeptRecipe} to {DatasetSessionLedger.RecipeVersion - 1} is kept under recipe {DatasetSessionLedger.RecipeVersion} and not made again for " +
                          "the row stripe, the green row fix, the known-defect repair or the tile grid laid out in the rectangle every sub " +
                          "reaches (its tiles stay where they are); --rebuild-session makes it again. One with no dark of its own whose camera has another dark is made again, " +
                          "for that dark now counts in its calibration. A session whose fingerprint moved is re-done from nothing (tiles, manifest " +
                          "rows, master and sidecars replaced), and so is a kept session of an older recipe that " +
                          "would have to be registered again; one the ledger has never seen is kept only " +
                          "where its PSF record lists exactly today's lights. Use the SAME roots and gates as " +
                          "the run being continued.",
        };
        var scratchRootOpt = new Option<string>("--scratch-root")
        {
            Description = "Parent for the per-session warped-sub scratch (a '_scratch' subdirectory " +
                          "is created and deleted there; the parent is never touched). Default: " +
                          "beside the output. Only a session integrated WITHOUT drizzle writes there, " +
                          "one ~117 MB float32 FITS per sub, read back by the integrator and the " +
                          "tiler and then deleted; a drizzled session writes nothing at all, because " +
                          "it integrates the raw CFA and its subs are re-warped on demand. So size " +
                          "this for the largest NON-DRIZZLED session, not the archive (~40 GB for " +
                          "300 subs), and put it on a fast local disk when the archive lives on a " +
                          "slow one: for those sessions it is the build's dominant I/O.",
            DefaultValueFactory = _ => "",
        };
        var noStageLightsOpt = new Option<bool>("--no-stage-lights")
        {
            Description = "Read every session's raw lights from the archive, instead of copying the next " +
                          "session's onto the scratch volume while the current one bakes (the default). " +
                          "For measuring what staging buys; a session already on the scratch volume, or too " +
                          "large for it, is never staged anyway.",
        };

        var noHeaderIndexOpt = new Option<bool>("--no-header-index")
        {
            Description = "Read every FITS header from its file, instead of reusing the headers the last scan " +
                          "stored for files that have not changed since (the default, under the scratch root's " +
                          "_header-index). For measuring what the index buys.",
        };

        var buildCommand = new Command("build", "Build the training tile set from raw archive lights.")
        {
            Options =
            {
                archiveRootOpt, outOpt,
                minExposureOpt, maxExposureOpt, excludeInstrumeOpt, excludeObjectOpt, excludePathOpt, holdOutOpt, rebuildSessionOpt, splitFromOpt, sessionOpt, parametersOpt, minSubsOpt,
                tileSizeOpt, cellsOpt, subsPerCellOpt, testFractionOpt, requireDarkOpt, requireGainMatchOpt, maxDarkDeltaTOpt, hotPixelSigmaOpt, warpInterpolationOpt, drizzleMinFramesOpt, debayerOpt, softwareOpt, discoverOnlyOpt, resumeOpt, fillMissingPsfOpt, forcePsfOpt, remeasureSubsOpt, siteOpt, scratchRootOpt,
                noStageLightsOpt, noHeaderIndexOpt,
            },
        };
        buildCommand.SetAction(async (parseResult, ct) =>
        {
            var roots = parseResult.Required(archiveRootOpt);
            foreach (var root in roots)
            {
                if (!Directory.Exists(root))
                {
                    consoleHost.WriteError($"Archive root does not exist: {root}");
                    return 1;
                }
            }
            var outDir = parseResult.Required(outOpt);
            var minExposure = parseResult.GetValue(minExposureOpt);
            var maxExposure = parseResult.GetValue(maxExposureOpt);
            if (minExposure <= 0 || maxExposure <= minExposure)
            {
                consoleHost.WriteError($"Invalid exposure range [{minExposure}, {maxExposure}] s.");
                return 1;
            }
            var drizzleMinFrames = parseResult.GetValue(drizzleMinFramesOpt);
            if (StackingPipeline.BuildRejector(drizzleMinFrames) is null)
            {
                consoleHost.WriteError($"--drizzle-min-frames {drizzleMinFrames} is too few: a stack of so few subs rejects nothing, so a satellite trail stays in.");
                return 1;
            }
            var debayer = parseResult.GetValue(debayerOpt);
            if (!DatasetBuildOptions.IsStoreDebayer(debayer))
            {
                consoleHost.WriteError($"--debayer {debayer} is not a demosaic a store can be baked by: a colour session must be demosaiced, by one method.");
                return 1;
            }

            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [.. roots],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(minExposure),
                MaxExposure = maxExposure is { } max ? TimeSpan.FromSeconds(max) : null,
                ExcludeInstrumePattern = parseResult.Required(excludeInstrumeOpt),
                ExcludeObjectPattern = parseResult.Required(excludeObjectOpt),
                MinSubsPerSession = parseResult.GetValue(minSubsOpt),
                TileSize = parseResult.GetValue(tileSizeOpt),
                CellsPerSession = parseResult.GetValue(cellsOpt),
                SubsPerCell = parseResult.GetValue(subsPerCellOpt),
                TestFraction = parseResult.GetValue(testFractionOpt),
                RequireDarkCalibration = parseResult.GetValue(requireDarkOpt),
                RequireGainMatch = parseResult.GetValue(requireGainMatchOpt),
                MaxDarkTemperatureDelta = parseResult.GetValue(maxDarkDeltaTOpt),
                HotPixelSigma = parseResult.GetValue(hotPixelSigmaOpt),
                WarpInterpolation = parseResult.GetValue(warpInterpolationOpt),
                DrizzleMinFrames = drizzleMinFrames,
                Debayer = debayer,
                SoftwareIncludePattern = parseResult.Required(softwareOpt),
                ScratchRoot = parseResult.Required(scratchRootOpt),
                StageLights = !parseResult.GetValue(noStageLightsOpt),
                UseHeaderIndex = !parseResult.GetValue(noHeaderIndexOpt),
                Resume = parseResult.GetValue(resumeOpt),
                FillMissingPsf = parseResult.GetValue(fillMissingPsfOpt),
                ForcePsfRemeasure = parseResult.GetValue(forcePsfOpt),
                RemeasureSubs = parseResult.GetValue(remeasureSubsOpt),
                FallbackSite = ParseSite(parseResult.GetValue(siteOpt)),
            };

            // User path exclusions append to the built-in processed-data defaults (never replace them).
            var extraExcludePaths = parseResult.GetValue(excludePathOpt);
            if (extraExcludePaths is { Length: > 0 })
            {
                options = options with { ExcludePathSegments = options.ExcludePathSegments.AddRange(extraExcludePaths) };
            }

            // The file is applied FIRST and the command line overrides it, so a standing decision
            // needs no flag and a one-off experiment needs no edit to the file.
            var parametersPath = parseResult.GetValue(parametersOpt) ?? DatasetParameters.FileName;
            var parameters = await DatasetParameters.ReadAsync(parametersPath, ct);
            if (!parameters.HeldOutSessions.IsDefaultOrEmpty)
            {
                options = options with { AlwaysHeldOutSessions = parameters.HeldOutSessionIds };
                consoleHost.WriteScrollable(
                    $"[dataset] {parameters.HeldOutSessions.Length} held-out session(s) from {parametersPath}");
            }

            if (!parameters.ExcludedSessions.IsDefaultOrEmpty)
            {
                // File only, by design: a session left out of the dataset is a standing decision, not a run's.
                options = options with { ExcludedSessions = parameters.ExcludedSessionIds };
                consoleHost.WriteScrollable(
                    $"[dataset] {parameters.ExcludedSessions.Length} excluded session(s) from {parametersPath}");
            }

            if (!parameters.ExcludePathSegments.IsDefaultOrEmpty)
            {
                options = options with { ExcludePathSegments = options.ExcludePathSegments.AddRange(parameters.ExcludePathSegments) };
            }

            if (parameters.TestFraction is { } tf)
            {
                options = options with { TestFraction = tf };
            }

            if (parseResult.GetValue(holdOutOpt) is { Length: > 0 } holdOut)
            {
                options = options with { AlwaysHeldOutSessions = [.. holdOut] };
            }

            if (parseResult.GetValue(splitFromOpt) is { Length: > 0 } splitFrom)
            {
                options = options with { SplitFrom = splitFrom };
            }

            if (parseResult.GetValue(rebuildSessionOpt) is { Length: > 0 } rebuild)
            {
                options = options with { RebuildSessionPatterns = [.. rebuild] };
            }

            if (parseResult.GetValue(sessionOpt) is { Length: > 0 } only)
            {
                options = options with { SessionPatterns = [.. only] };
            }

            consoleHost.WriteScrollable($"[dataset] scanning {roots.Length} root(s) for raw lights ...");
            // ONE scan, listed here and then handed to the build, which used to scan the archive again.
            var scan = await SessionDiscovery.ScanAsync(options, logger,
                new SynchronousProgress<string>(line => consoleHost.WriteScrollable(line)), cancellationToken: ct);
            var (sessions, stats) = SessionDiscovery.Discover(scan, options);

            consoleHost.WriteScrollable(
                $"[dataset] scanned {stats.Scanned} FITS: {stats.Sessions} sessions / {stats.Lights} lights kept; " +
                $"dropped {stats.NotLight} non-light, {stats.ExposureOutOfRange} exposure-out-of-range, " +
                $"{stats.InstrumentExcluded} excluded-instrument, {stats.SoftwareExcluded} excluded-software, " +
                $"{stats.ObjectExcluded} excluded-object, " +
                $"{stats.PathExcluded} excluded-path, " +
                (stats.RejectedAtCapture > 0 ? $"{stats.RejectedAtCapture} rejected-at-capture (BAD_ prefix), " : "") +
                (stats.ExcludedSessionIds.Length > 0 ? $"{stats.ExcludedSessionIds.Length} excluded session(s) (dataset parameters), " : "") +
                (stats.NoSessionDir > 0
                    ? $"{stats.NoSessionDir} no-session-dir (frames sitting under a frame-type folder " +
                      "directly at the root: point --archive-root one level deeper, at the tree that " +
                      "holds session directories), "
                    : "") +
                $"{stats.ProductExcluded} products, {stats.Duplicates} duplicates, " +
                $"{stats.SessionsTooSmall} too-small sessions");

            // The filter census, printed before the per-session lines: it is what tells you whether
            // a night needs a sidecar (a large "(no FILTER header)" count) and whether one filter is
            // spelled two ways, both of which are invisible in the session list itself.
            var byFilter = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var session in sessions)
            {
                var key = session.FilterName.Length > 0 ? session.FilterName : "(no FILTER header)";
                byFilter[key] = byFilter.GetValueOrDefault(key) + session.Lights.Length;
            }
            if (byFilter.Count > 0)
            {
                consoleHost.WriteScrollable(
                    "[dataset] filters: " + string.Join(", ", byFilter.Select(kv => $"{kv.Key} x{kv.Value}")));
            }

            if (stats.Sidecar is { IsEmpty: false } sc)
            {
                consoleHost.WriteScrollable(
                    $"[dataset] {FrameMetaSidecarResolver.FileName}: {sc.Files} file(s), " +
                    $"filled {sc.FilterFilled} frame filter(s)" +
                    (sc.FilterAlreadyPresent > 0 ? $", {sc.FilterAlreadyPresent} frame(s) already had one" : "") +
                    (sc.Malformed > 0 ? $", {sc.Malformed} MALFORMED (ignored)" : ""));
            }

            foreach (var session in sessions)
            {
                var first = session.Lights[0].Meta;
                consoleHost.WriteScrollable(
                    $"[dataset]   {session.Id}: {session.Lights.Length} lights, " +
                    $"{first.ExposureDuration.TotalSeconds:0}s g{first.Gain}");
            }

            if (parseResult.GetValue(discoverOnlyOpt))
            {
                return 0;
            }

            // Full build: scan -> sessions + calibration groups -> pinned split -> per session
            // (resolve calibrator -> register -> export tiles) -> parity gate -> PSF/noise report.
            var progress = new SynchronousProgress<string>(s => consoleHost.WriteScrollable(s));
            // The solver the rest of the CLI uses, so a retained master carries a WCS and every
            // consumer downstream can colour-calibrate and identify what is in it without solving the
            // file again. Null when no solver is configured, which simply retains masters as before.
            var result = await DatasetBuildRunner.RunAsync(options, scan, logger, progress, plateSolverFactory, ct);

            // A stopped run says so in its summary line, so no wrapper reading that line can take it for a finished one.
            consoleHost.WriteScrollable(
                $"[dataset] {(result.Stopped ? $"STOPPED by {DatasetBuildRunner.StopFileName} after " : "")}{result.Registered}/{result.Sessions} sessions" +
                $"{(result.Resumed > 0 ? $" (+{result.Resumed} resumed)" : "")} -> {result.TotalTiles} tiles" +
                $"{(result.Failed > 0 ? $" ({result.Failed} FAILED, see log)" : "")}" +
                $"{(result.SkippedNoDark > 0 ? $" ({result.SkippedNoDark} skipped: no dark calibration)" : "")}" +
                $"{(result.PsfRemeasured > 0 ? $" ({result.PsfRemeasured} PSF re-measured)" : "")}; " +
                $"{result.TestSessions} test sessions held out; " +
                $"parity {(result.ParityChecked ? result.ParityMaxDiff == 0d ? "OK" : $"DIFF {result.ParityMaxDiff}" : "n/a")}");
            consoleHost.WriteScrollable($"[dataset] manifest: {result.ManifestPath}");
            consoleHost.WriteScrollable($"[dataset] split:    {result.SplitPath}");
            consoleHost.WriteScrollable($"[dataset] report:   {result.ReportPath}");
            consoleHost.WriteScrollable($"[dataset] psf store: {result.PsfStorePath}");
            if (result.PsfMissing > 0)
            {
                consoleHost.WriteScrollable(
                    $"[dataset] WARNING: {result.PsfMissing} session(s) have tiles but no PSF record, so the report does not " +
                    $"cover them. Re-run with --fill-missing-psf to measure them (tiles are left untouched, but a session that an older " +
                    $"recipe made is stacked and exported again whole).");
            }

            // A non-zero parity diff means the stored tiles no longer equal the C# stretch of their
            // source -- train/inference skew. Fail the command so CI catches it.
            return result.ParityChecked && result.ParityMaxDiff != 0d ? 1 : 0;
        });

        return new Command("dataset", "Training-dataset tooling (see docs/plans/ai-denoise-deconv.md).")
        {
            Subcommands =
            {
                buildCommand,
                BuildReportCommand(consoleHost),
                BuildGradientReportCommand(),
                BuildSkyModelCommand(),
                BuildStarlessPlatesCommand(),
                BuildRepairPlatesCommand(),
                BuildGradientExportCommand(),
                BuildDegradeCommand(),
                BuildStarlessEvalCommand(),
                BuildStarlessCheckCommand(),
                BuildTeacherMaskCommand(),
                BuildTeacherMaskKnotsCommand(),
                BuildSkyTextureCommand(),
                BuildSyntheticBackgroundCommand(),
                BuildSyntheticClusterCommand(),
                BuildFillProbeCommand(),
                BuildPlateMasksCommand(),
                BuildStarShapesCommand(),
                BuildBrightCellsCommand(),
                BuildDrawCensusCommand(),
                BuildCheckTrainingCommand(),
                BuildGalaxyNucleiCommand(),
                BuildNoiseCheckCommand(),
                BuildNoisePlanesCommand(),
                BuildPairCommand(),
                BuildCoverageCommand(consoleHost),
                BuildMastersCommand(consoleHost),
                // The header-surgery family. tag-card is the general form; the others exist because
                // they carry knowledge a keyword alone does not (filter identity, both frame-type
                // cards at once, which frame types may be replaced).
                BuildTagFilterCommand(),
                BuildTagObjectCommand(),
                BuildTagSiteElevationCommand(),
                BuildTagCardGenericCommand(),
                BuildTagFrameTypeCommand(),
                BuildRelabelFrameTypeCommand(),
                // Archive dedup: relink turns a raw frame and its curated twin into one file with two
                // names; prune retires a raw folder once every file in it has a name elsewhere.
                BuildRelinkCommand(),
                BuildPruneCommand(),
            },
        };
    }

    /// <summary>
    /// <c>tianwen dataset masters</c>: every retained master of a bake as one JSON array, answered by
    /// the product's own rules (which <c>.fits</c> is a coverage sidecar, which suffix is a pier
    /// side, how a stats record maps to a file, where the sky is) so that nothing downstream has to
    /// restate them. The dataset gallery's row builder used to list the folder itself and mirrored
    /// three of those rules; each had already produced a wrong number once.
    /// </summary>
    private Command BuildMastersCommand(IConsoleHost consoleHost)
    {
        var storeOpt = new Option<string>("--store", "-s")
        {
            Description = "Bake output root, the directory holding session-masters/ and stats/.",
            Required = true,
        };
        // A file, never standard output: the console logger writes there too (every `dbug:` line in
        // a Debug build, any warning in Release), and a JSON array with a log line in front of it is
        // not a JSON array. The coverage and report verbs write files for the same reason.
        var outOpt = new Option<string>("--out", "-o")
        {
            Description = "Path the JSON array is written to (atomically: written beside it and renamed).",
            Required = true,
        };
        var skyPatchOpt = new Option<int>("--sky-patch")
        {
            Description = "Side, in pixels, of the darkest square to locate on each master (the same square " +
                          "background neutralisation measures), reported as skyPatchX / skyPatchY. 0 reads no " +
                          "pixels and reports null. Default 320.",
            DefaultValueFactory = _ => 320,
        };

        var command = new Command("masters",
            "List a bake's retained session masters as JSON: name, path, pier side, sidecar, plate solution, " +
            "header identity, stacked and measured sub counts, optical train, master FWHM and the sky patch.")
        {
            Options = { storeOpt, outOpt, skyPatchOpt },
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var store = Path.GetFullPath(parseResult.Required(storeOpt));
            if (!Directory.Exists(Path.Combine(store, RetainedMasterStore.DirectoryName)))
            {
                consoleHost.WriteError($"No {RetainedMasterStore.DirectoryName}/ under {store}: not a bake output root.");
                return 1;
            }
            var skyPatch = parseResult.GetValue(skyPatchOpt);
            var outPath = Path.GetFullPath(parseResult.Required(outOpt));

            var entries = await DatasetMasterInventory.ListAsync(
                store, skyPatch > 0 ? skyPatch : null, logger,
                progress: new SynchronousProgress<string>(line => consoleHost.WriteScrollable(line)),
                cancellationToken: ct);

            // Atomic: written beside the target and renamed, so a reader never sees half a table.
            var tmp = outPath + ".partial";
            await using (var file = File.Create(tmp))
            {
                await DatasetMasterInventory.WriteJsonAsync(entries, file, ct);
            }
            File.Move(tmp, outPath, overwrite: true);
            consoleHost.WriteScrollable($"[masters] {entries.Length} master(s) -> {outPath}");
            return 0;
        });

        return command;
    }

    /// <summary>
    /// <c>tianwen dataset coverage</c>: one TSV row per session stating what calibration a bake
    /// would resolve (dark / flat / pedestal / dark-scaling bias / bias availability / APP BPM
    /// presence, each with gain + offset + temperature + exposure + epoch). A sibling of
    /// <c>build</c> rather than a flag on it because it writes no tiles, needs no output dataset,
    /// and must include sessions a build would skip (the row FLAGS below-threshold sessions
    /// instead of hiding them).
    /// </summary>
    private Command BuildCoverageCommand(IConsoleHost consoleHost)
    {
        var archiveRootOpt = new Option<string[]>("--archive-root")
        {
            Description = "Archive root scanned recursively for lights + calibration (repeatable).",
            Required = true,
            AllowMultipleArgumentsPerToken = true,
        };
        var outOpt = new Option<string>("--out", "-o")
        {
            Description = "Directory the report files are written into (created if missing): " +
                          "calibration-coverage.tsv + calibration-coverage.md.",
            Required = true,
        };
        var softwareOpt = new Option<string>("--software")
        {
            Description = "Case-insensitive wildcard on SWCREATE; only LIGHTS authored by matching " +
                          "software get a row (e.g. '*N.I.N.A.*'). Calibration frames resolve " +
                          "regardless of authoring tool. Empty = no filter.",
            DefaultValueFactory = _ => "",
        };
        var minExposureOpt = new Option<double>("--min-exposure")
        {
            Description = "Minimum light exposure in seconds (the bake's own gate).",
            DefaultValueFactory = _ => 10d,
        };
        var maxExposureOpt = new Option<double?>("--max-exposure")
        {
            Description = "Maximum light exposure in seconds (the bake's own gate); omit for no limit.",
        };
        var minSubsOpt = new Option<int>("--min-subs")
        {
            Description = "The bake threshold the below_bake_min_subs column is judged against. " +
                          "Sessions below it still get a row; this only sets where the flag flips.",
            DefaultValueFactory = _ => 10,
        };
        var requireGainMatchOpt = new Option<bool>("--require-gain-match")
        {
            Description = "Resolve darks under the strict gain gate (the production default). Pass " +
                          "'--require-gain-match false' to see what a lenient run would pick instead.",
            DefaultValueFactory = _ => true,
        };
        var maxDarkDeltaTOpt = new Option<double?>("--max-dark-delta-t")
        {
            Description = "Reject darks further than this many degrees C from the lights, as the " +
                          "bake would with the same flag. Omit for no limit.",
        };

        var command = new Command("coverage",
            "Per-session calibration coverage over the archive, resolved by the production matcher " +
            "(never a parallel scan): flats, dark-flats matching those flats, biases, darks/master " +
            "darks/BPMs, light counts, filter provenance, and gain/offset for each. Output is a " +
            "parsable TSV plus a markdown rollup.")
        {
            Options =
            {
                archiveRootOpt, outOpt, softwareOpt, minExposureOpt, maxExposureOpt, minSubsOpt,
                requireGainMatchOpt, maxDarkDeltaTOpt,
            },
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var archiveRoots = parseResult.Required(archiveRootOpt);
            foreach (var root in archiveRoots)
            {
                if (!Directory.Exists(root))
                {
                    consoleHost.WriteError($"Archive root does not exist: {root}");
                    return 1;
                }
            }
            var outDir = parseResult.Required(outOpt);

            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [.. archiveRoots.Select(Path.GetFullPath)],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(parseResult.GetValue(minExposureOpt)),
                MaxExposure = parseResult.GetValue(maxExposureOpt) is { } maxExposure ? TimeSpan.FromSeconds(maxExposure) : null,
                MinSubsPerSession = parseResult.GetValue(minSubsOpt),
                SoftwareIncludePattern = parseResult.GetValue(softwareOpt) ?? "",
                RequireGainMatch = parseResult.GetValue(requireGainMatchOpt),
                MaxDarkTemperatureDelta = parseResult.GetValue(maxDarkDeltaTOpt),
            };

            var result = await CalibrationCoverageReport.WriteAsync(
                options, outDir, logger,
                progress: new SynchronousProgress<string>(line => consoleHost.WriteScrollable(line)),
                cancellationToken: ct);

            consoleHost.WriteScrollable($"[coverage] {result.Sessions} session(s) -> {result.TsvPath}");
            consoleHost.WriteScrollable($"[coverage] rollup: {result.SummaryPath}");
            return 0;
        });

        return command;
    }

    /// <summary>
    /// <c>tianwen dataset report</c> re-renders the PSF/noise report from what is already on disk.
    ///
    /// <para>A sibling command rather than a <c>build --report-only</c> flag, for one concrete
    /// reason: <c>build</c> requires <c>--archive-root</c>, and a re-render must work with the
    /// archive unmounted, since it never reads it. Threading an exemption through that required
    /// option would either weaken the guard for real builds or replace its error message with a
    /// hand-rolled one. This also drops fifteen build options that would all be meaningless here.</para>
    /// </summary>
    private static Command BuildReportCommand(IConsoleHost consoleHost)
    {
        var outOpt = new Option<string>("--out", "-o")
        {
            Description = "Dataset output root to re-render in place (the one a build wrote).",
            Required = true,
        };

        var command = new Command("report",
            "Re-render stats/psf-noise-report.md from stats/psf-sessions.jsonl. No archive scan, " +
            "nothing re-measured, no tile touched -- for when the report's INPUTS changed but the " +
            "measurements did not (a telescope alias, a rendering fix). Sessions come from the tile " +
            "manifest. To re-MEASURE, that is 'build --fill-missing-psf' (fills gaps) or '--force-psf' " +
            "(replaces records).")
        {
            Options = { outOpt },
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var outDir = parseResult.Required(outOpt);
            if (!Directory.Exists(outDir))
            {
                consoleHost.WriteError($"Dataset output root does not exist: {outDir}");
                return 1;
            }

            var result = await DatasetBuildRunner.RunAsync(
                // No archive roots, and that is the feature: a re-render reads the output directory
                // only, so it works with the archive disk unmounted.
                new DatasetBuildOptions { ArchiveRoots = [], OutputDir = outDir, ReportOnly = true },
                progress: new SynchronousProgress<string>(line => consoleHost.WriteScrollable(line)),
                cancellationToken: ct);

            consoleHost.WriteScrollable($"[dataset] report: {result.ReportPath}");
            if (result.PsfMissing > 0)
            {
                consoleHost.WriteScrollable(
                    $"[dataset] WARNING: {result.PsfMissing} session(s) have tiles but no PSF record, so the " +
                    $"report does not cover them. A re-render cannot fix that (the profile is measured on the " +
                    $"session master); use 'dataset build --fill-missing-psf'.");
            }
            return 0;
        });

        return command;
    }

    /// <summary>
    /// <c>tianwen dataset gradient-report</c>: run the classical background fit over retained session
    /// masters and render <c>stats/gradient-report.md</c> (docs/plans/gradient-remover-training.md, G1).
    /// Sibling of <c>report</c>: reads masters, never the archive, never the tiles; accumulates in
    /// <c>stats/gradient-masters.jsonl</c> so a killed run keeps what it finished and a re-run only
    /// measures what is new.
    /// </summary>
    private Command BuildGradientReportCommand()
    {
        var mastersOpt = new Option<string[]>("--masters")
        {
            Description = "A directory of master FITS files (not recursive) or a single master; repeatable.",
            Required = true,
            AllowMultipleArgumentsPerToken = true,
        };
        var outOpt = new Option<string>("--out", "-o")
        {
            Description = "Output root; the store and report land under <out>/stats.",
            Required = true,
        };
        var noSweepOpt = new Option<bool>("--no-sweep")
        {
            Description = "Skip the threshold sweep (eight extra fits per master) and record the default fit only.",
        };
        var noSolveOpt = new Option<bool>("--no-solve")
        {
            Description = "Do not plate-solve; the frame's horizon and Moon directions stay unknown.",
        };
        var forceOpt = new Option<bool>("--force")
        {
            Description = "Re-measure masters already in the store (the new record wins; nothing is erased).",
        };

        var command = new Command("gradient-report",
            "Fit every master with the classical background extractor and report the gradient distribution " +
            "(amplitude in background sigma, direction against the horizon and the Moon, shape, and how far " +
            "the two reasoned thresholds move the model).")
        {
            Options = { mastersOpt, outOpt, noSweepOpt, noSolveOpt, forceOpt },
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var files = ImmutableArray.CreateBuilder<string>();
            foreach (var entry in parseResult.GetValue(mastersOpt) ?? [])
            {
                if (Directory.Exists(entry))
                {
                    files.AddRange(FileEnumeration.EnumerateFiles(entry, MasterExtensions, recursive: false));
                }
                else if (File.Exists(entry))
                {
                    files.Add(entry);
                }
                else
                {
                    consoleHost.WriteError($"--masters entry does not exist: {entry}");
                    return 1;
                }
            }
            if (files.Count == 0)
            {
                consoleHost.WriteError("No master FITS files found under --masters.");
                return 1;
            }

            var solve = !parseResult.GetValue(noSolveOpt);
            if (solve && plateSolverFactory is null)
            {
                consoleHost.WriteScrollable("[gradient] no plate solver is available on this host; running as --no-solve");
                solve = false;
            }

            var result = await DatasetGradientReport.RunAsync(
                new DatasetGradientReport.RunOptions(files.ToImmutable(), parseResult.Required(outOpt),
                    Sweep: !parseResult.GetValue(noSweepOpt), Solve: solve, Force: parseResult.GetValue(forceOpt)),
                plateSolverFactory, logger,
                progress: new SynchronousProgress<string>(line => consoleHost.WriteScrollable(line)),
                cancellationToken: ct);

            consoleHost.WriteScrollable(
                $"[gradient] measured {result.Measured} ({result.Solved} solved), skipped {result.Skipped} ({result.Backfilled} given their scale), failed {result.Failed}; report: {result.ReportPath}");
            return result.Failed > 0 && result.Measured == 0 ? 2 : 0;
        });

        return command;
    }

    /// <summary>
    /// <c>tianwen dataset sky-model</c>: fit the expected sky of each site, rig, filter, exposure and bin from the lights under
    /// the named folders and keep it in AppData (#1974). A thin call of <c>ExpectedSkyFitter</c> and <c>ExpectedSkyStore</c>.
    /// </summary>
    private Command BuildSkyModelCommand()
    {
        var foldersArg = new Argument<string[]>("folders")
        {
            Description = "Folders of light frames, searched recursively (an archive root such as ./captures).",
            Arity = ArgumentArity.OneOrMore,
        };
        var command = new Command("sky-model",
            "Fit an expected sky per site, rig, filter, exposure and bin from clear frames (twilight and rejected names left out) and save it.")
        {
            Arguments = { foldersArg },
        };
        command.SetAction(async (parseResult, ct) =>
        {
            var folders = parseResult.GetValue(foldersArg) ?? [];
            foreach (var folder in folders)
            {
                if (!Directory.Exists(folder))
                {
                    consoleHost.WriteError($"Folder does not exist: {folder}");
                    return 1;
                }
            }
            // With the catalogue the zero point of every frame whose header holds a WCS is fitted too; without it the sky alone is.
            var result = await ExpectedSkyFitter.FitAsync(folders, logger, new SynchronousProgress<string>(line => consoleHost.WriteScrollable(line)), ct, objectDb);
            await ExpectedSkyStore.SaveAsync(consoleHost.External, result.Entries, ct);
            foreach (var entry in result.Entries)
            {
                var m = entry.Model;
                var zeroPoint = m.HasZeroPoint
                    ? string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"zero point {m.ZeroPoint0:0.00} - {m.Extinction:0.00} X mag (scatter {m.ZeroPointScatter:0.00}, {m.ZeroPointCount} frames)")
                    : "no zero point (no frames with a WCS)";
                consoleHost.WriteScrollable(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{entry.Key.Describe()}: {m.FrameCount} of {m.OfferedCount} frames, {entry.Nights} nights, terms [{string.Join(' ', m.Terms)}], level scatter {m.LevelScatter:0.000}, gradient scatter {m.GradientScatter:0.000}, {zeroPoint}"));
            }
            consoleHost.WriteScrollable(
                $"[sky-model] {result.FilesSeen} files, {result.Measured} measured, {result.Rejected} rejected by name, {result.Twilight} twilight, {result.NotLights} not usable lights, {result.Unmeasured} unmeasured, {result.WithZeroPoint} with a zero point; {result.Entries.Length} models saved to {ExpectedSkyStore.PathFor(consoleHost.External)}, {result.TooFew} keys had too few frames or nights");
            return 0;
        });
        return command;
    }

    /// <summary>
    /// <c>tianwen dataset starless-plates</c>: every named master through the classical starless plate builder, its
    /// plate and fill mask written, its measures (residual at subtracted sites, leftovers, the fill on known pixels)
    /// in a JSONL store and a markdown table (docs/plans/star-remover-training.md, R0).
    /// </summary>
    private Command BuildStarlessPlatesCommand()
    {
        var mastersOpt = new Option<string[]>("--masters")
        {
            Description = "A directory of master FITS files (not recursive) or a single master; repeatable.",
            Required = true,
            AllowMultipleArgumentsPerToken = true,
        };
        var outOpt = new Option<string>("--out", "-o")
        {
            Description = "Output root; plates land under <out>/plates, the store and report under <out>/stats.",
            Required = true,
        };
        var noPlatesOpt = new Option<bool>("--no-plates")
        {
            Description = "Measure only; do not write the plates and their masks.",
        };
        var probeOpt = new Option<int>("--probe-holes")
        {
            Description = "Holes per radius for the fill probe on known pixels (0 skips it).",
            DefaultValueFactory = _ => 100,
        };
        var forceOpt = new Option<bool>("--force")
        {
            Description = "Measure masters already in the store again (the new record wins; nothing is erased).",
        };
        var profilesOnlyOpt = new Option<bool>("--profiles-only")
        {
            Description = "Build no plate: give each plate already in <out>/plates the field profile its builder subtracted with " +
                          "(<stem>_plate.profile.json), where it has none (every one with --force), checked against the store's record, which also says whether the giants were taken out first.",
        };

        var noGiantStepOpt = new Option<bool>("--no-giant-step")
        {
            Description = "Do not take the giant stars out first. By default a star as bright as Antares is measured on the master itself, its halo, "
                + "rays, spikes and reflection, and taken out before the builder, which has one form for every star, sees it (image remove-giants "
                + "is the step alone). Not with --profiles-only, which follows each plate's record.",
        };
        var colourGapOpt = new Option<float>("--colour-gap")
        {
            CustomParser = result =>
            {
                if (!float.TryParse(result.Tokens[0].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var gap)
                    || !float.IsFinite(gap) || gap < 0f)
                {
                    result.AddError("--colour-gap must be a finite number of pixels, 0 or more.");
                    return 0f;
                }
                return gap;
            },
            DefaultValueFactory = _ => StarlessPlateOptions.Default.ColourGapPx,
            Description = "From so far off green on, px, a master's red or blue has its stars taken out where it lies, not where green's are; how far it lies "
                + "off is read from the stars, in the corner where it is furthest. 0 takes every star out of all colours at one place. Not with --profiles-only, "
                + "which follows each plate's record.",
        };
        var catalogueOpt = ImageSubCommand.CoreCatalogueOption();
        catalogueOpt.Description = "The star catalogue asked, on a plate-solved master, which points of light can be stars: a small nebula it has no star for "
            + "stays in the plate, a catalogued star on a nebula goes (auto: the star database ASTAP installs, else the embedded catalogue; none: by form alone).";
        // The conversion and the range check are one custom parser: reading a converted value in a validator throws
        // InvalidOperationException out of Parse when the token is not a number.
        var detectionSigmaOpt = new Option<float?>("--detection-sigma")
        {
            CustomParser = result =>
            {
                if (result.Tokens.Count == 0)
                {
                    return null;
                }
                if (!float.TryParse(result.Tokens[0].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sigma)
                    || !float.IsFinite(sigma) || sigma <= 0f)
                {
                    result.AddError("--detection-sigma must be a finite number above 0.");
                    return null;
                }
                return sigma;
            },
            Description = "The finder's threshold for a point source, in the filtered plane's noise (the design's 5). For measuring what " +
                          "another threshold finds and costs (#2203). Use a fresh --out (or --force): masters already in the store are skipped, " +
                          "so a store that holds some is a mixture of thresholds, told apart only by each run's line in the provenance file. " +
                          "Not with --profiles-only, which builds no plate.",
        };

        var command = new Command("starless-plates",
            "Build the classical starless plate of each master (PSF subtraction plus inpainting) and report what it left: " +
            "the residual at subtracted stars, the point sources still on the plate, and the fill measured on known pixels. " +
            "Resumes: a master already in the store is skipped. Create <out>/" + DatasetStarlessReport.StopFileName +
            " to stop before the next master.")
        {
            Options = { mastersOpt, outOpt, noPlatesOpt, probeOpt, forceOpt, profilesOnlyOpt, catalogueOpt, noGiantStepOpt, colourGapOpt, detectionSigmaOpt },
        };
        // --profiles-only builds no plate, so a threshold there would be recorded as the one the plates were made with.
        command.Validators.Add(result =>
        {
            // Presence, not the converted value: reading it throws when the token was not a number (the option's parser has said so).
            if (result.GetResult(detectionSigmaOpt) is not null && result.GetValue(profilesOnlyOpt))
            {
                result.AddError("--detection-sigma cannot be combined with --profiles-only: no plate is built, the plates keep the threshold they were made with.");
            }
            if (result.GetValue(noGiantStepOpt) && result.GetValue(profilesOnlyOpt))
            {
                result.AddError("--no-giant-step cannot be combined with --profiles-only: each profile is measured as its plate was built, by the store's record.");
            }
            if (result.GetResult(colourGapOpt) is { Implicit: false } && result.GetValue(profilesOnlyOpt))
            {
                result.AddError("--colour-gap cannot be combined with --profiles-only: each profile is measured as its plate was built, by the store's record.");
            }
        });

        command.SetAction(async (parseResult, ct) =>
        {
            var files = ImmutableArray.CreateBuilder<string>();
            foreach (var entry in parseResult.GetValue(mastersOpt) ?? [])
            {
                if (Directory.Exists(entry))
                {
                    files.AddRange(FileEnumeration.EnumerateFiles(entry, MasterExtensions, recursive: false)
                        .Where(static f => !TianWen.Lib.Imaging.Stacking.IntegrationFitsWriter.IsMapSidecarPath(f)));
                }
                else if (File.Exists(entry))
                {
                    files.Add(entry);
                }
                else
                {
                    consoleHost.WriteError($"--masters entry does not exist: {entry}");
                    return 1;
                }
            }
            if (files.Count == 0)
            {
                consoleHost.WriteError("No master FITS files found under --masters.");
                return 1;
            }

            var result = await DatasetStarlessReport.RunAsync(
                new DatasetStarlessReport.RunOptions(files.ToImmutable(), parseResult.Required(outOpt),
                    WritePlates: !parseResult.GetValue(noPlatesOpt), ProbeHoles: parseResult.GetValue(probeOpt), Force: parseResult.GetValue(forceOpt),
                    ProfilesOnly: parseResult.GetValue(profilesOnlyOpt),
                    Plate: StarlessPlateOptions.Default with
                    {
                        DetectionSigma = parseResult.GetValue(detectionSigmaOpt) ?? StarlessPlateOptions.Default.DetectionSigma,
                        ColourGapPx = parseResult.GetValue(colourGapOpt),
                    },
                    Catalogue: CoreCatalogue.Parse(parseResult.GetValue(catalogueOpt)), GiantsFirst: !parseResult.GetValue(noGiantStepOpt)),
                logger,
                progress: new SynchronousProgress<string>(line => consoleHost.WriteScrollable(line)),
                embedded: objectDb,
                cancellationToken: ct);

            consoleHost.WriteScrollable(
                $"[starless] {(result.Stopped ? $"STOPPED by {DatasetStarlessReport.StopFileName}: " : "")}measured {result.Measured}, skipped {result.Skipped}, failed {result.Failed}; report: {result.ReportPath}");
            return result.Failed > 0 && result.Measured == 0 ? 2 : 0;
        });

        return command;
    }

    /// <summary>
    /// <c>tianwen dataset repair-plates</c>: every plate of a starless-plates root repaired against its master
    /// (<see cref="DatasetPlateRepair"/>, <see cref="StarlessPlateRepair"/>) into a new root the training export reads as a store.
    /// </summary>
    private Command BuildRepairPlatesCommand()
    {
        var platesOpt = new Option<string>("--plates")
        {
            Description = "The source root (a starless-plates output, or a teacher's combined plates): its plates/ folder is read, never written.",
            Required = true,
        };
        var mastersOpt = new Option<string[]>("--masters")
        {
            Description = "Folders the masters are looked for in as <stem>.fits, in order (a bake's session-masters); repeatable.",
            Required = true,
            AllowMultipleArgumentsPerToken = true,
        };
        var outOpt = new Option<string>("--out", "-o") { Description = "The new root: plates/ and stats/ land here.", Required = true };
        var catalogueOpt = ImageSubCommand.CoreCatalogueOption();
        catalogueOpt.Description = "The star catalogue asked to tell a catalogued star inside a galaxy's core from its nucleus (a plate-solved "
            + "master only): auto (the star database ASTAP installs, else the embedded Tycho-2), embedded (Tycho-2 alone), or none (no "
            + "catalogue: nothing is protected and every core stays as the plate had it, so no galaxy's core is put back).";
        var onlyOpt = new Option<string[]>("--only")
        {
            Description = "Repair only these plates, by stem (the sanitised session id); repeatable.",
            AllowMultipleArgumentsPerToken = true,
        };
        var sessionsFileOpt = new Option<string>("--sessions-file")
        {
            Description = "A file of session ids, one a line (an export's session list): repair only their plates, with any --only.",
        };
        var forceOpt = new Option<bool>("--force") { Description = "Repair plates the new root's store already holds again." };
        var coreMinPeakOpt = new Option<double?>("--core-min-peak")
        {
            Description = "How far a galaxy's core must stand over the sky to be looked for, in the noise between neighbouring pixels (default 50). "
                + "A drizzled master's reads about 1.5 times a demosaiced one's, so the same galaxy stands lower: give 30 for a drizzled store. "
                + "The resume skips by plate stem and does not look at the bar, so into an --out already built at another bar a plate "
                + "reports skipped and nothing changes: use a new --out, or --force.",
        };
        coreMinPeakOpt.Validators.Add(static r =>
        {
            if (CoreMinPeakError(r.GetValueOrDefault<double?>()) is { } error)
            {
                r.AddError(error);
            }
        });
        var command = new Command("repair-plates",
            "Repair every plate of a starless-plates root against its master into a new root of the same layout: a catalogued galaxy's "
            + "core put back where the master is plate-solved and the catalogue tells its stars from a nucleus (the catalogued stars "
            + "inside the core stay removed; an unsolved master, and a cluster's or a nebula's core, keep the plate's own), then the "
            + "digs filled and the plate held at or under the input, "
            + "as image remove-stars does after its remover. The plate's sidecars are copied beside it. Resumes; create <out>/"
            + DatasetPlateRepair.StopFileName + " to stop before the next plate.")
        {
            Options = { platesOpt, mastersOpt, outOpt, catalogueOpt, onlyOpt, sessionsFileOpt, forceOpt, coreMinPeakOpt },
        };
        command.SetAction(async (parseResult, ct) =>
        {
            var root = parseResult.Required(platesOpt);
            var platesDir = Path.Combine(root, "plates");
            if (!Directory.Exists(platesDir))
            {
                consoleHost.WriteError($"no plates folder in {root}");
                return 1;
            }
            var masterDirs = (parseResult.GetValue(mastersOpt) ?? []).ToImmutableArray();
            foreach (var dir in masterDirs.Where(static d => !Directory.Exists(d)))
            {
                consoleHost.WriteError($"--masters folder does not exist: {dir}");
                return 1;
            }
            var stems = (parseResult.GetValue(onlyOpt) ?? []).ToList();
            if (parseResult.GetValue(sessionsFileOpt) is { } sessionsFile)
            {
                if (!File.Exists(sessionsFile))
                {
                    consoleHost.WriteError($"--sessions-file does not exist: {sessionsFile}");
                    return 1;
                }
                var listed = (await File.ReadAllLinesAsync(sessionsFile, ct))
                    .Select(static l => l.Trim()).Where(static l => l.Length > 0).Select(DatasetPlateRepair.StemOf).ToList();
                if (listed.Count == 0)
                {
                    // An empty stem list means every plate to the run: a truncated file must not repair the whole root.
                    consoleHost.WriteError($"--sessions-file lists no session: {sessionsFile}");
                    return 1;
                }
                stems.AddRange(listed);
            }
            var result = await DatasetPlateRepair.RunAsync(
                new DatasetPlateRepair.RunOptions(platesDir, masterDirs, parseResult.Required(outOpt),
                    CoreCatalogue.Parse(parseResult.GetValue(catalogueOpt)), [.. stems], parseResult.GetValue(forceOpt), parseResult.GetValue(coreMinPeakOpt)),
                objectDb, logger, new SynchronousProgress<string>(line => consoleHost.WriteScrollable(line)), ct);
            consoleHost.WriteScrollable(
                $"[repair] {(result.Stopped ? $"STOPPED by {DatasetPlateRepair.StopFileName}: " : "")}repaired {result.Repaired}, skipped {result.Skipped}, no master {result.Missing}, failed {result.Failed}");
            return result.Failed > 0 && result.Repaired == 0 ? 2 : 0;
        });
        return command;
    }

    /// <summary>
    /// <c>tianwen dataset gradient-export</c>: every retained master of a bake reduced to the gradient
    /// model's square on the whole canvas, beside its presence plane, the classical surface and the
    /// covariates (docs/plans/gradient-remover-training.md, G2). Reads the bake's masters, ledger, pinned
    /// split and G1's store; never the archive.
    /// </summary>
    private Command BuildGradientExportCommand()
    {
        var bakeOpt = new Option<string>("--bake")
        {
            Description = "The bake root: its session-masters, stats/sessions.jsonl and test-sessions.txt are read.",
            Required = true,
        };
        var outOpt = new Option<string>("--out", "-o")
        {
            Description = "Output root: the manifest and the frames directory land here.",
            Required = true,
        };
        var sizeOpt = new Option<int>("--size")
        {
            Description = "The model's square input, pixels.",
            DefaultValueFactory = _ => DatasetGradientFrameExporter.DefaultSize,
        };
        var storeOpt = new Option<string?>("--gradient-store")
        {
            Description = "G1's store for the covariates and scale (default: <bake>/stats/gradient-masters.jsonl).",
        };
        var forceOpt = new Option<bool>("--force")
        {
            Description = "Re-export masters already in the manifest.",
        };
        var onlyOpt = new Option<string[]>("--only")
        {
            Description = "Export only masters whose file name contains one of these (ordinal, case-insensitive); repeatable.",
            AllowMultipleArgumentsPerToken = true,
        };
        var parallelOpt = new Option<int>("--parallel")
        {
            Description = "Masters exported at once (default: a quarter of the cores). Each holds about 2 GB on a 26 MP colour master, so memory bounds it.",
            DefaultValueFactory = _ => Math.Max(1, Environment.ProcessorCount / 4),
        };

        var command = new Command("gradient-export",
            "Reduce every retained master to the gradient model's square, linear and on the whole canvas, with a " +
            "presence plane, the classical surface, the coverage depth and G1's covariates (G2).")
        {
            Options = { bakeOpt, outOpt, sizeOpt, storeOpt, forceOpt, onlyOpt, parallelOpt },
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var bake = parseResult.Required(bakeOpt);
            var only = parseResult.GetValue(onlyOpt) ?? [];
            var masters = RetainedMasterStore.EnumerateMasters(bake)
                .Where(path => only.Length == 0 || only.Any(o => Path.GetFileName(path).Contains(o, StringComparison.OrdinalIgnoreCase)))
                .ToImmutableArray();
            if (masters.Length == 0)
            {
                consoleHost.WriteError($"No retained masters under {bake}.");
                return 1;
            }

            var store = parseResult.GetValue(storeOpt) ?? Path.Combine(bake, "stats", DatasetGradientReport.StoreFileName);
            if (!File.Exists(store))
            {
                consoleHost.WriteScrollable($"[gradient-export] no G1 store at {store}; rows carry no covariates and take the scale from each header");
            }

            var result = await DatasetGradientFrameExporter.RunAsync(
                new DatasetGradientFrameExporter.ExportOptions(
                    masters,
                    Path.Combine(bake, "stats", DatasetSessionLedger.FileName),
                    Path.Combine(bake, DatasetSplitWriter.TestSessionsFileName),
                    store,
                    Path.Combine(bake, "stats", DatasetPsfStore.FileName),
                    parseResult.Required(outOpt),
                    parseResult.GetValue(sizeOpt),
                    parseResult.GetValue(forceOpt),
                    parseResult.GetValue(parallelOpt)),
                logger,
                progress: new SynchronousProgress<string>(line => consoleHost.WriteScrollable(line)),
                cancellationToken: ct);

            consoleHost.WriteScrollable(
                $"[gradient-export] exported {result.Exported} ({result.Test} test, {result.UnknownSplit} with no session; " +
                $"{result.NoFlat} with no flat, {result.FlatUnknown} with no calibration record), skipped {result.Skipped}, failed {result.Failed}; manifest: {result.ManifestPath}");
            return result.Failed > 0 && result.Exported == 0 ? 2 : 0;
        });

        return command;
    }

    private static readonly string[] MasterExtensions = [".fits", ".fit", ".fits.gz", ".fit.gz", ".fz"];

    /// <summary>
    /// <c>tianwen dataset starless-eval</c>: R2's eval (docs/plans/star-remover-training.md, section 5). Scores a star
    /// remover's outputs on a Stars-mode export's draws (<see cref="StarRemovalEval"/>), beside the input and the plate as
    /// the two references, and writes <c>starless-eval.json</c> into the outputs directory.
    /// </summary>
    private Command BuildStarlessEvalCommand()
    {
        var exportOpt = new Option<string>("--export")
        {
            Description = "The Stars-mode export the draws came from (its injections.jsonl and plates).",
            Required = true,
        };
        var outputsOpt = new Option<string>("--outputs")
        {
            Description = "The model's outputs: a directory with outputs.jsonl (a draw's tile and its output's path per row).",
            Required = true,
        };
        var reportNameOpt = new Option<string>("--report-name")
        {
            Description = $"The report's file name in the outputs directory ({StarRemovalEval.ReportFileName} by default). A re-score " +
                "under a name of its own never replaces a report a registration was read from.",
        };
        var command = new Command("starless-eval",
            "Score a star remover's outputs against the stars a Stars-mode export injected: completeness by significance band, " +
            "what is left on the footprints and changed on the sky, and dark speckles against their null.")
        {
            Options = { exportOpt, outputsOpt, reportNameOpt },
        };
        command.SetAction(async (parseResult, ct) =>
        {
            var export = parseResult.Required(exportOpt);
            var outputs = parseResult.Required(outputsOpt);
            var report = await StarRemovalEval.RunAsync(export, outputs, parseResult.GetValue(reportNameOpt), ct);
            consoleHost.WriteScrollable($"[starless-eval] {report.Draws} draws, {report.Stars} stars read, from {outputs}");
            foreach (var arm in report.Arms)
            {
                consoleHost.WriteScrollable(
                    $"[starless-eval] {arm.Name}: removed " +
                    string.Join(", ", arm.Completeness.Select(static b => $"{b.Band} {b.Rate:P1} of {b.Stars}")) +
                    $"; footprint rms {arm.FootprintRms:F3} sigma, sky rms {arm.SkyRms:F3} sigma; speckled " +
                    string.Join(", ", arm.Speckles.Select(static b => $"{b.Band} {b.Rate:P1} of {b.Sites}")) +
                    $", null {arm.SpeckleNull.Rate:P1} of {arm.SpeckleNull.Sites}");
                consoleHost.WriteScrollable(
                    $"[starless-eval]   {arm.Name}: clean " +
                    string.Join(", ", arm.Completeness.Skip(1).Select(static b => $"{b.Band} {b.CleanRate:P1}, dug {b.DugRate:P1}")) +
                    $"; sky mean {arm.Sky.Mean:F3} (" + string.Join("/", arm.Sky.ChannelMean.Select(static m => m.ToString("F3", CultureInfo.InvariantCulture))) +
                    $"), level rms {arm.Sky.LevelRms:F3}, about-level rms {arm.Sky.AboutLevelRms:F3}, noise ratio {arm.Sky.NoiseRatio:F3}; " +
                    $"footprint per draw p50 {arm.Footprint.P50:F2} p90 {arm.Footprint.P90:F2} max {arm.Footprint.Max:F2}, " +
                    $"worst draws' share {arm.Footprint.WorstShare:P1}; the plate's own {arm.PlateSources.Sources} sources: " +
                    $"{arm.PlateSources.TakenRate:P1} taken (core {arm.PlateSources.CoreMean:F2}), sky near them " +
                    $"{arm.PlateSources.NearMean:F3} mean {arm.PlateSources.NearRms:F3} rms over {arm.PlateSources.NearPixels}, far " +
                    $"{arm.PlateSources.FarMean:F3} mean {arm.PlateSources.FarRms:F3} rms over {arm.PlateSources.FarPixels}; " +
                    $"a plain L2's squared error: footprints {arm.Loss.Footprints:P1} (bright cores {arm.Loss.BrightCores:P1}), " +
                    $"sky near the plate's sources {arm.Loss.SkyNearSources:P1}, far {arm.Loss.SkyFar:P1}");
                static string PerChannel(IEnumerable<double> values, string format)
                    => string.Join("/", values.Select(v => v.ToString(format, CultureInfo.InvariantCulture)));
                consoleHost.WriteScrollable(
                    $"[starless-eval]   {arm.Name}: in colour, clean " +
                    string.Join(", ", arm.Colour.Completeness.Skip(1).Select(static b => $"{b.Band} {b.CleanRate:P1}, dug {b.DugRate:P1}")) +
                    $"; footprint per channel mean {PerChannel(arm.Colour.FootprintChannelMean, "F3")}, dark {PerChannel(arm.Colour.FootprintChannelDark, "P2")} " +
                    $"(luminance {arm.Colour.FootprintDark:P2}), bright {PerChannel(arm.Colour.FootprintChannelBright, "P2")}; " +
                    $"channel noise over the luminance's {PerChannel(arm.Colour.ChannelNoise, "F2")}");
            }
            return 0;
        });
        return command;
    }

    /// <summary>
    /// <c>tianwen dataset sky-texture</c>: R2d's D1 (docs/plans/star-remover-training.md). The star-free sky of every plate
    /// a plate builder wrote, per starlet scale and background class (<see cref="SkyTexture"/>): what a synthetic background
    /// must reproduce under the scales a star lives at.
    /// </summary>
    private Command BuildSkyTextureCommand()
    {
        var platesOpt = new Option<string>("--plates")
        {
            Description = "A plate builder's plates directory (<stem>_plate.fits with <stem>_plate.profile.json).",
            Required = true,
        };
        var outOpt = new Option<string>("--out", "-o")
        {
            Description = $"The report, a JSONL row a plate (resumes: a plate already in it is skipped; {SkyTextureReport.StopFileName} " +
                          "beside it stops the run before the next plate). Never inside a bake store.",
            Required = true,
        };
        var command = new Command("sky-texture",
            "Measure each starless plate's star-free sky per starlet scale (1 to 32 px) and background class: the robust energy, " +
            "the kurtosis and the power-law index above the noise, away from every source the plate kept.")
        {
            Options = { platesOpt, outOpt },
        };
        command.SetAction(async (parseResult, ct) =>
        {
            var plates = parseResult.Required(platesOpt);
            if (!Directory.Exists(plates))
            {
                consoleHost.WriteError($"--plates does not exist: {plates}");
                return 1;
            }
            var outPath = parseResult.Required(outOpt);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)) ?? ".");
            var result = await SkyTextureReport.RunAsync(plates, outPath, new SynchronousProgress<string>(line => consoleHost.WriteScrollable(line)), ct);
            consoleHost.WriteScrollable(
                $"[sky-texture] {(result.Stopped ? $"STOPPED by {SkyTextureReport.StopFileName}: " : "")}measured {result.Measured}, " +
                $"skipped {result.Skipped}, failed {result.Failed}; report: {result.OutPath}");
            return result.Failed > 0 && result.Measured == 0 ? 2 : 0;
        });
        return command;
    }

    /// <summary>
    /// #2796: why <c>--core-min-peak</c> cannot go as given, or null: a bar is a positive, finite number of noise units.
    /// </summary>
    internal static string? CoreMinPeakError(double? bar) =>
        bar is { } b && !(b > 0.0 && double.IsFinite(b)) ? "--core-min-peak must be a positive number" : null;

    /// <summary>
    /// #2739: why <c>--giants-listed-by-size</c> cannot go as given, or null: it lists the giants of <c>--giant-stars</c> in the
    /// catalogue planes of a Stars-mode draw, so it needs <c>--catalogue</c>, <c>--giant-stars</c> and <c>--mode stars</c>. (On real
    /// pairs the exporter's own <see cref="DatasetDegradationExporter.RealPairsRefusal"/> refuses it.)
    /// </summary>
    internal static string? GiantsListedBySizeConflict(bool giantsListedBySize, bool catalogue, bool giantStars, bool starsMode)
    {
        if (!giantsListedBySize)
        {
            return null;
        }
        if (!starsMode)
        {
            return "--giants-listed-by-size lists injected giants; it needs --mode stars";
        }
        if (!giantStars)
        {
            return "--giants-listed-by-size lists the giants of --giant-stars; give that too";
        }
        return catalogue ? null : "--giants-listed-by-size lists the giants in the catalogue planes; give --catalogue too";
    }

    /// <summary>#2824: the refusal of <c>--max-field-swelling</c> or <c>--star-width-spread</c> outside <c>--mode stars</c>, which would
    /// otherwise drop them without a word; null where there is none.</summary>
    internal static string? StarWidthOptionsError(DatasetDegradationExporter.DegradationMode mode, double? maxFieldSwelling, string? starWidthSpread)
    {
        if (mode == DatasetDegradationExporter.DegradationMode.Stars)
        {
            return null;
        }
        if (maxFieldSwelling is not null)
        {
            return "--max-field-swelling reads the drawn stars' width; it needs --mode stars";
        }
        return starWidthSpread is not null ? "--star-width-spread draws injected stars; it needs --mode stars" : null;
    }

    /// <summary>#2824: <c>--star-width-spread</c>'s <c>sigma,widest</c>: sigma in (0, 0.5], widest in (1, the narrowest knot).</summary>
    internal static bool TryParseStarWidthSpread(string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out StarWidthSpread? spread)
    {
        spread = null;
        var parts = text.Split(',');
        if (parts.Length != 2
            || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var sigma)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var widest)
            || !(sigma > 0.0 && sigma <= 0.5) || !(widest > 1.0 && widest < StarWidthSpread.NarrowestKnotWidths))
        {
            return false;
        }
        spread = new StarWidthSpread(sigma, widest);
        return true;
    }

    /// <summary>
    /// #2794: why <c>--reflection-offset</c>, <c>--reflection-wide-colour</c> or <c>--reflection-through-psf</c> cannot go as given, or
    /// null: each shapes the nebulae of <c>--reflection-nebulae</c>, so each needs it.
    /// </summary>
    internal static string? ReflectionShapeConflict(bool offset, bool wideColour, bool throughPsf, bool reflectionNebulae)
        => (offset || wideColour || throughPsf) && !reflectionNebulae
            ? "--reflection-offset, --reflection-wide-colour and --reflection-through-psf shape the nebulae of --reflection-nebulae; give that too"
            : null;

    /// <summary>
    /// #2739: why <c>--burnt-core-star</c> cannot go as given, or null: it puts a giant-shaped star beside each burnt core, spiked by
    /// the optics and listed by its size, so it needs <c>--mode stars</c>, <c>--burnt-cores</c>, <c>--giant-stars</c>,
    /// <c>--spikes-by-optics</c>, <c>--catalogue</c> and <c>--giants-listed-by-size</c>. (On real pairs the exporter's own
    /// <see cref="DatasetDegradationExporter.RealPairsRefusal"/> refuses it.)
    /// </summary>
    internal static string? BurntCoreStarConflict(bool burntCoreStar, bool burntCores, bool giantStars, bool spikesByOptics, bool catalogue,
        bool giantsListedBySize, bool starsMode)
    {
        if (!burntCoreStar)
        {
            return null;
        }
        if (!starsMode)
        {
            return "--burnt-core-star draws an injected star; it needs --mode stars";
        }
        foreach (var (given, name) in new[] { (burntCores, "--burnt-cores"), (giantStars, "--giant-stars"), (spikesByOptics, "--spikes-by-optics"),
            (catalogue, "--catalogue"), (giantsListedBySize, "--giants-listed-by-size") })
        {
            if (!given)
            {
                return $"--burnt-core-star draws a star beside each burnt core in the shape of a giant, spiked by the optics and listed by its size; give {name} too";
            }
        }
        return null;
    }

    /// <summary>
    /// #2739: why <c>--spikes-by-optics</c> and its companions cannot go as given, or null: it draws spikes by the optics, so it is
    /// not given with <c>--star-spikes</c> or <c>--star-spike-angle</c>; it draws on injected stars, so it needs <c>--mode stars</c>;
    /// and <c>--optics</c> and <c>--spike-share</c> shape it, so they need it. (On real pairs the exporter's own
    /// <see cref="DatasetDegradationExporter.RealPairsRefusal"/> refuses it.)
    /// </summary>
    internal static string? SpikesByOpticsConflict(bool spikesByOptics, bool starSpikes, bool starSpikeAngle, bool starsMode, bool companions)
    {
        if (!spikesByOptics)
        {
            return companions ? "--optics, --spike-share and --spikes-as-measured shape --spikes-by-optics; give that too" : null;
        }
        if (starSpikes || starSpikeAngle)
        {
            return "--spikes-by-optics draws spikes by the optics; it is not given with --star-spikes or --star-spike-angle";
        }
        return starsMode ? null : "--spikes-by-optics draws on injected stars; it needs --mode stars";
    }

    /// <summary>What --spikes-as-measured is not given with, as the message to print: a share, since every star wide enough carries its rays,
    /// and a lens of a blade count no star of the archive shows. Null when the given set is allowed.</summary>
    internal static string? SpikesAsMeasuredConflict(bool spikesAsMeasured, bool spikeShare, ImmutableArray<SpikeOpticsOverride> overrides)
    {
        if (!spikesAsMeasured)
        {
            return null;
        }
        if (spikeShare)
        {
            return "--spikes-as-measured puts the optics' rays on every star wide enough; it takes no --spike-share";
        }
        return overrides.FirstOrDefault(static o => o.Blades is { } blades && !SpikesByOptics.IsMeasured(blades)) is { } unmeasured
            ? $"--optics {unmeasured.Filter}=lens{unmeasured.Blades}: --spikes-as-measured has the rays of lenses of 8 and 9 blades"
            : null;
    }

    /// <summary>
    /// The stars arm's flags that cannot be given together (wing cut, channel relations, chromatic width and the wing relation
    /// clamp), as the message to print, or null when the given set is allowed.
    /// </summary>
    internal static string? StarArmConflict(bool clampWingRelations, bool channelWingCut, bool chromaticWidth, bool channelRelations)
    {
        if (clampWingRelations && channelWingCut)
        {
            return "--clamp-wing-relations and --channel-wing-cut are two arms; give one";
        }
        if (clampWingRelations && chromaticWidth)
        {
            return "--clamp-wing-relations and --chromatic-width are two arms; give one: the clamp solves each wing against the " +
                   "master's own channel widths, so it would not hold a star whose widths the chromatic width set";
        }
        if (channelWingCut && channelRelations)
        {
            return "--channel-wing-cut and --channel-relations are two arms; give one";
        }
        if (chromaticWidth && (channelRelations || channelWingCut))
        {
            return "--chromatic-width and --channel-relations or --channel-wing-cut are two arms; give one";
        }
        return null;
    }

    /// <summary>
    /// <c>tianwen dataset synthetic-background</c>: R2d's D2 and D3 generator over any starless plate, a cell centred on each
    /// point asked for beside the plate's own cutout (<see cref="SyntheticBackgroundPreview"/>).
    /// </summary>
    /// <summary>
    /// R2e's steer as the verbs take it (<c>--steer</c>): strength,exponent[,wander[,fine]], the strength in [0, 1], the
    /// exponent positive, the wander (radians) and the fine gain not negative. Null, with the reason, when it does not parse.
    /// </summary>
    private static SyntheticBackground.Steering? ParseSteer(string text, out string error)
    {
        error = $"--steer takes strength,exponent[,wander[,fine]] with strength in [0, 1], a positive exponent, a wander in radians and a non-negative fine gain, got '{text}'";
        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        var values = new double[4];
        if (parts.Length is < 2 or > 4)
        {
            return null;
        }
        for (var i = 0; i < parts.Length; i++)
        {
            if (!double.TryParse(parts[i], CultureInfo.InvariantCulture, out values[i]))
            {
                return null;
            }
        }
        if (values[0] is < 0 or > 1 || values[1] <= 0 || values[2] < 0 || values[3] < 0)
        {
            return null;
        }
        error = "";
        return new SyntheticBackground.Steering(values[0], values[1], values[2], values[3]);
    }

    /// <summary>
    /// <c>tianwen dataset fill-probe</c>: R2e's S4 read over a store's starless plates, R0's fill probe with today's fill
    /// and with the conditional draw of the steered texture, on the same holes (<see cref="StarlessFillProbeRun"/>).
    /// </summary>
    private Command BuildFillProbeCommand()
    {
        var platesOpt = new Option<string>("--plates") { Description = "The store's starless plates folder (<stem>_plate.fits with its masks and profile beside it).", Required = true };
        var listOpt = new Option<string?>("--list") { Description = "A file of plate stems, one a line, to probe (default: every plate)." };
        var holesOpt = new Option<int>("--holes") { Description = "Holes cut a radius, at 3, 6, 12 and 24 px.", DefaultValueFactory = _ => 100 };
        var steerOpt = new Option<string>("--steer")
        {
            Description = "The textured fill's steer, strength,exponent[,wander[,fine]] (synthetic-background's --steer).",
            DefaultValueFactory = _ => "0.5,2,0.8,1",
        };
        var outOpt = new Option<string>("--out", "-o") { Description = "The JSONL report, a row a plate; a plate already in it is skipped.", Required = true };
        var command = new Command("fill-probe",
            "Probe R0's fill and R2e's textured fill on the same holes cut where each plate's truth is known, and write a row a plate. " +
            "Resumes; <out folder>/" + StarlessFillProbeRun.StopFileName + " stops it before the next plate.")
        {
            Options = { platesOpt, listOpt, holesOpt, steerOpt, outOpt },
        };
        command.SetAction(async (parseResult, ct) =>
        {
            if (ParseSteer(parseResult.Required(steerOpt), out var steerError) is not { } steering)
            {
                consoleHost.WriteError(steerError);
                return 1;
            }
            var stems = parseResult.GetValue(listOpt) is { } list
                ? (await File.ReadAllLinesAsync(list, ct)).Select(static l => l.Trim()).Where(static l => l.Length > 0).ToArray()
                : [];
            var result = await StarlessFillProbeRun.RunAsync(parseResult.Required(platesOpt), parseResult.Required(outOpt), stems,
                parseResult.GetValue(holesOpt), steering,
                new SynchronousProgress<string>(line => consoleHost.WriteScrollable(line)), ct);
            consoleHost.WriteScrollable(
                $"[fill-probe] {(result.Stopped ? "STOPPED: " : "")}measured {result.Measured}, skipped {result.Skipped}, failed {result.Failed}; report: {result.OutPath}");
            return result.Failed > 0 ? 1 : 0;
        });
        return command;
    }

    private Command BuildSyntheticBackgroundCommand()
    {
        var plateOpt = new Option<string>("--plate") { Description = "A starless plate FITS on its master's unit scale (a plate builder's, or a starless from image remove-stars).", Required = true };
        var fwhmOpt = new Option<double>("--fwhm") { Description = "The master's PSF width in pixels: the plate's scales from 4 of them up are kept, the finer drawn anew.", Required = true };
        var atOpt = new Option<string?>("--at") { Description = "Cell centres, x,y pairs separated by ';' (default: the frame's middle)." };
        var sizeOpt = new Option<int>("--size") { Description = "The cell's size in pixels (the exporter's is 256).", DefaultValueFactory = _ => 256 };
        var seedOpt = new Option<int>("--seed") { Description = "Seed for the texture, the knots and the noise.", DefaultValueFactory = _ => 1 };
        var noNoiseOpt = new Option<bool>("--no-noise") { Description = "The noise-free background (default: white noise at the plate's own)." };
        var outOpt = new Option<string>("--out", "-o") { Description = "The folder plate_<x>_<y>.fits and synthetic_<x>_<y>.fits are written to. Never inside a bake store.", Required = true };
        var steerOpt = new Option<string?>("--steer")
        {
            Description = "R2e's S2: draw the texture along the plate's coarse orientation, as strength,exponent[,wander[,fine]] (the " +
                          "share of its variance steered where the coarse structure is fully coherent, the angular window's cos power, " +
                          "the spread in radians of a smooth random turn away from the coarse orientation, and S2b's gain on the " +
                          "plate's own fine-scale coherence where its fine scales hold signal). Default: the isotropic texture R2d's " +
                          "arm B was taught on.",
        };
        var texturedOpt = new Option<int>("--textured") { Description = "Also the centres of this many cells of a --size grid that hold the most texture to draw." };
        var tailsOpt = new Option<bool>("--tails-from-plate")
        {
            Description = "S3's tails: the log-normal's width set per pixel from the kurtosis the plate's own fine scales hold above " +
                          "their noise, each drawn scale held to unit local RMS (default: one width, 0.8, as R2d's arm B was drawn).",
        };
        var measureOpt = new Option<bool>("--measure")
        {
            Description = "R2e's S3: read both cells' luminance with sky-texture's measure (coherence and alignment per scale) and " +
                          "write every pair to structure.jsonl beside them.",
        };
        var noKnotsOpt = new Option<bool>("--no-knots") { Description = "S3: the synthetic cells without their knots, the texture alone (the exporter always draws them)." };
        var previewNebulaKnotsOpt = new Option<bool>("--nebula-knots")
        {
            Description = "The knots drawn as a nebula's: where the plate's fine scales hold signal, a few times its RMS, at its colour, " +
                          "an elongated one along the local contour under a steer (default: D3's, three a cell at 5 to 200 noise sigma).",
        };
        var command = new Command("synthetic-background",
            "Draw R2d's synthetic starless background (the plate's coarse scales, a turbulent texture at the scales a star lives " +
            "at held to the plate's own local signal, and knots that are never the PSF) at cells centred where asked, each " +
            "beside the plate's own cutout there.")
        {
            Options = { plateOpt, fwhmOpt, atOpt, sizeOpt, seedOpt, noNoiseOpt, outOpt, steerOpt, texturedOpt, measureOpt, tailsOpt, noKnotsOpt, previewNebulaKnotsOpt },
        };
        command.SetAction(parseResult =>
        {
            var centres = new List<(int X, int Y)>();
            foreach (var pair in (parseResult.GetValue(atOpt) ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var xy = pair.Split(',', StringSplitOptions.TrimEntries);
                if (xy.Length != 2 || !int.TryParse(xy[0], CultureInfo.InvariantCulture, out var x) || !int.TryParse(xy[1], CultureInfo.InvariantCulture, out var y))
                {
                    consoleHost.WriteError($"--at takes x,y pairs separated by ';': '{pair}' is not one");
                    return 1;
                }
                centres.Add((x, y));
            }
            SyntheticBackground.Steering? steering = null;
            if (parseResult.GetValue(steerOpt) is { } steerText)
            {
                if (ParseSteer(steerText, out var steerError) is not { } parsed)
                {
                    consoleHost.WriteError(steerError);
                    return 1;
                }
                steering = parsed;
            }
            var fwhm = parseResult.GetValue(fwhmOpt);
            var (written, noise) = SyntheticBackgroundPreview.Run(parseResult.Required(plateOpt), parseResult.Required(outOpt),
                fwhm, centres, parseResult.GetValue(sizeOpt), parseResult.GetValue(seedOpt), !parseResult.GetValue(noNoiseOpt),
                steering, parseResult.GetValue(texturedOpt), parseResult.GetValue(measureOpt), parseResult.GetValue(tailsOpt), !parseResult.GetValue(noKnotsOpt), parseResult.GetValue(previewNebulaKnotsOpt));
            consoleHost.WriteScrollable(string.Create(CultureInfo.InvariantCulture,
                $"[synthetic-background] the plate's noise {string.Join(" / ", noise.Select(static n => n.ToString("G3", CultureInfo.InvariantCulture)))}; {written.Length} cell(s):"));
            var drawn = SyntheticBackground.FirstKeptScale(fwhm);
            foreach (var w in written)
            {
                consoleHost.WriteScrollable($"[synthetic-background]   ({w.X}, {w.Y}): {w.PlatePath} | {w.SyntheticPath}");
                if (w is { Plate: { } p, Synthetic: { } s })
                {
                    // Per drawn scale: coherence over white noise's, and alignment with the coarse structure, plate then synthetic.
                    consoleHost.WriteScrollable("[synthetic-background]     " + string.Join("; ", Enumerable.Range(0, drawn).Select(j => string.Create(CultureInfo.InvariantCulture,
                        $"{1 << j} px coherence {p.Scales[j].Coherence - p.NoiseCoherence[j]:+0.000;-0.000} / {s.Scales[j].Coherence - s.NoiseCoherence[j]:+0.000;-0.000}, " +
                        $"alignment {p.Scales[j].Alignment:+0.000;-0.000} / {s.Scales[j].Alignment:+0.000;-0.000}"))));
                }
            }
            return 0;
        });
        return command;
    }

    /// <summary>
    /// <c>tianwen dataset synthetic-cluster</c>: synthetic crowded-cluster scenes drawn from one master's own stars, profiles,
    /// noise and nebula (<see cref="SyntheticClusterRun"/>), each with its stars-only and starless truth.
    /// </summary>
    private Command BuildSyntheticClusterCommand()
    {
        var masterOpt = new Option<string>("--master") { Description = "The master the scenes copy (its units, header and optics).", Required = true };
        var plateOpt = new Option<string>("--plate")
        {
            Description = "Its starless plate from tianwen dataset starless-plates, with <stem>_plate.stars.csv and <stem>_plate.profile.json beside it.",
            Required = true,
        };
        var outOpt = new Option<string>("--out", "-o") { Description = "Output directory.", Required = true };
        var atOpt = new Option<string>("--at") { Description = "The scene's top-left corner in the master's frame, x,y: the optics there are the scene's.", DefaultValueFactory = _ => "0,0" };
        var sizeOpt = new Option<int>("--size") { Description = "The scene's side, pixels.", DefaultValueFactory = _ => 1024 };
        var seedOpt = new Option<int>("--seed") { Description = "The sky's seed; every variant of one seed holds the same stars.", DefaultValueFactory = _ => 1 };
        var rotationsOpt = new Option<string>("--rotations") { Description = "Sky rotations, degrees, comma separated; each a re-render.", DefaultValueFactory = _ => "0,90,37" };
        var opticsOpt = new Option<string>("--optics")
        {
            Description = "Comma separated: plain (green's Moffat in every channel, no chromatic aberration), measured (the plate builder's own " +
                          "profile per channel), lateral (measured plus each channel magnified by --lateral-ppm about the frame's centre).",
            DefaultValueFactory = _ => "plain,measured,lateral",
        };
        var nebulaOpt = new Option<string>("--nebula") { Description = "Nebula strengths over the sky, comma separated (0 for none, 1 the plate's own).", DefaultValueFactory = _ => "0,0.5" };
        var nebulaAtOpt = new Option<string>("--nebula-at") { Description = "Where in the master's frame the nebula is drawn from, x,y; default the scene's centre." };
        var clusterStarsOpt = new Option<int>("--cluster-stars") { Description = "Resolved stars in the cluster (King profile).", DefaultValueFactory = _ => 3000 };
        var coreOpt = new Option<double>("--core-radius") { Description = "The King core radius, pixels.", DefaultValueFactory = _ => 40.0 };
        var tidalOpt = new Option<double>("--tidal-radius") { Description = "The King tidal radius, pixels.", DefaultValueFactory = _ => 400.0 };
        var fieldDensityOpt = new Option<double>("--field-density") { Description = "Resolved field stars per square pixel.", DefaultValueFactory = _ => 0.005 };
        var saturatedOpt = new Option<int>("--saturated") { Description = "Saturated stars, from the master's own saturated pool.", DefaultValueFactory = _ => 6 };
        var glowShareOpt = new Option<double>("--glow-share") { Description = "The unresolved stars' share of all starlight, in the starless truth.", DefaultValueFactory = _ => 0.25 };
        var glowSlopeOpt = new Option<double>("--glow-slope") { Description = "The unresolved stars' luminance function, N(>a) ~ a^-slope.", DefaultValueFactory = _ => 0.75 };
        var lateralOpt = new Option<string>("--lateral-ppm") { Description = "--optics lateral: each channel's radial scale, ppm, comma separated.", DefaultValueFactory = _ => "0,0,0" };
        var groupsOpt = new Option<int>("--sub-clusters") { Description = "Compact star clusters inside the cluster (the LMC's own).", DefaultValueFactory = _ => 0 };
        var groupHalfLightOpt = new Option<string>("--sub-cluster-half-light")
        {
            Description = "Each group's half-light radius, min,max pixels, drawn log-uniform between them (King, tidal three core radii). " +
                          "The defaults of the three --sub-cluster ranges are the LMC's catalogued clusters measured in the Tarantula master at " +
                          "2.87 arcsec a pixel.",
            DefaultValueFactory = _ => "4.1,11.8",
        };
        var groupStarsOpt = new Option<string>("--sub-cluster-stars") { Description = "Each group's resolved stars, min,max, drawn uniform.", DefaultValueFactory = _ => "2,12" };
        var groupGlowOpt = new Option<string>("--sub-cluster-glow")
        {
            Description = "Each group's unresolved light, min,max in the master's units (green amplitude times pixels), drawn log-uniform.",
            DefaultValueFactory = _ => "0.1,0.8",
        };
        var nebulaKnotsOpt = new Option<bool>("--nebula-knots")
        {
            Description = "Draw the background generator's own knots into the nebula (fine structure that is not the PSF, kept in the starless " +
                          "truth), as many per area as the exporter's cells hold, and write each scene's list as <name>_knots.csv.",
        };
        var minSeparationOpt = new Option<double>("--min-separation")
        {
            Description = "The least distance between two resolved stars, pixels: the catalogue is already de-blended, so stars placed closer " +
                          "than its builder separates blend into one brighter star. 0 for none.",
            DefaultValueFactory = _ => 0.0,
        };
        var faintGrainInTruthOpt = new Option<bool>("--faint-grain-in-truth")
        {
            Description = "Keep the faint populations' own grain from 16 px up in the starless truth (the rule of 2026-10-20 and every " +
                          "cluster export before 2026-11-26). Without it the truth holds their smooth expected light alone and the grain " +
                          "is in the stars truth.",
        };
        var poolMarginOpt = new Option<int>("--pool-margin")
        {
            Description = "Draw the stars from the catalogue inside the scene's window grown by this many pixels (its own part of the field's " +
                          "brightness and colour); below 0, from the whole frame.",
            DefaultValueFactory = _ => -1,
        };
        var nebulaPlateOpt = new Option<string?>("--nebula-plate")
        {
            Description = "A plate to read the nebula's large scales from instead of --plate (a more thoroughly cleaned one).",
        };
        var nebulaTextureFromOpt = new Option<int>("--nebula-texture-from")
        {
            Description = "The finest scale the nebula's texture is drawn at, pixels (a power of two, 1 to 32): finer, its knots read as stars.",
            DefaultValueFactory = _ => 1 << SyntheticClusterScene.NebulaTextureFromScale,
        };
        var nebulaLogNormalOpt = new Option<double>("--nebula-lognormal")
        {
            Description = "The nebula texture's log-normal width: 0 a Gaussian field, 0.8 the synthetic background's own.",
            DefaultValueFactory = _ => 0.0,
        };
        var exportSkiesOpt = new Option<int>("--export-skies")
        {
            Description = "Write training tiles instead of scenes: this many skies from --seed on, each with its own rotation, nebula (on with " +
                          "probability --nebula-share) and cluster, in every --optics, cut into 256 px cells as a Stars-mode export's (target the " +
                          "noisy starless truth, input the composite, their noise planes, an all-ones loss mask); every tenth seed held out whole. " +
                          "Resumable, and several runs over disjoint seeds may share one --out. 0 renders scenes.",
            DefaultValueFactory = _ => 0,
        };
        var nebulaShareOpt = new Option<double>("--nebula-share") { Description = "--export-skies: the share of skies with a nebula.", DefaultValueFactory = _ => 2.0 / 3.0 };
        var concurrencyOpt = new Option<int>("--concurrency") { Description = "--export-skies: skies rendered at once over the one shared source.", DefaultValueFactory = _ => 4 };
        var exportMaxGroupsOpt = new Option<int>("--export-max-groups")
        {
            Description = "--export-skies: each sky draws 0 to this many compact groups (the scene table records each sky's count); 0 draws " +
                          "none. The cap leaves every other value of a sky as it was.",
            DefaultValueFactory = _ => SyntheticClusterExport.DefaultMaxGroups,
        };
        var clusterStretchOpt = new Option<string?>("--stretch-from")
        {
            Description = "--export-skies: whose parameters both halves of a tile are stretched with, as degrade --mode stars: master (the " +
                          "default, the master's own, as inference stretches it, #1776) or plate (H6, every cluster export before). One --out " +
                          "holds one stretch.",
        };
        var command = new Command("synthetic-cluster",
            "Render synthetic crowded-cluster scenes from one master's own stars (brightness and colour from its starless plate's catalogue), " +
            "profiles, noise and nebula: a King-profile cluster over a field, the stars too faint to find, optionally a nebula (the background " +
            "generator driven by the plate's scales from 64 px up), in several optics and sky rotations of one sky. Each scene is written as " +
            "<name>.fits (with the master's noise), <name>_starless.fits (noise-free: sky, nebula and the broad faint populations' smooth " +
            "light; their grain from 16 px up too with --faint-grain-in-truth), <name>_starless_noisy.fits (the same with the composite's own noise draw), <name>_stars.fits (the " +
            "composite less the starless, noise-free and signed: every star, a compact cluster's whole), <name>_unresolved.fits (the faint " +
            "stars the starless light stands for) and <name>_truth.csv.")
        {
            Options = { masterOpt, plateOpt, outOpt, atOpt, sizeOpt, seedOpt, rotationsOpt, opticsOpt, nebulaOpt, nebulaAtOpt, clusterStarsOpt, coreOpt, tidalOpt,
                fieldDensityOpt, saturatedOpt, glowShareOpt, glowSlopeOpt, lateralOpt, groupsOpt, groupHalfLightOpt, groupStarsOpt, groupGlowOpt,
                poolMarginOpt, minSeparationOpt, nebulaPlateOpt, nebulaTextureFromOpt, nebulaLogNormalOpt, nebulaKnotsOpt, exportSkiesOpt,
                nebulaShareOpt, concurrencyOpt, exportMaxGroupsOpt, clusterStretchOpt, faintGrainInTruthOpt },
        };
        command.SetAction(async (parseResult, ct) =>
        {
            static bool TryPair(string? text, out (int X, int Y) pair)
            {
                pair = default;
                var xy = (text ?? "").Split(',', StringSplitOptions.TrimEntries);
                if (xy.Length != 2 || !int.TryParse(xy[0], CultureInfo.InvariantCulture, out var x) || !int.TryParse(xy[1], CultureInfo.InvariantCulture, out var y))
                {
                    return false;
                }
                pair = (x, y);
                return true;
            }
            static ImmutableArray<double>? Doubles(string text)
            {
                var values = ImmutableArray.CreateBuilder<double>();
                foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                    {
                        return null;
                    }
                    values.Add(v);
                }
                return values.ToImmutable();
            }
            if (!TryPair(parseResult.GetValue(atOpt), out var at))
            {
                consoleHost.WriteError("--at takes x,y");
                return 1;
            }
            var size = parseResult.GetValue(sizeOpt);
            var nebulaAt = (at.X + (size / 2), at.Y + (size / 2));
            if (parseResult.GetValue(nebulaAtOpt) is { } nebulaAtText && !TryPair(nebulaAtText, out nebulaAt))
            {
                consoleHost.WriteError("--nebula-at takes x,y");
                return 1;
            }
            if (Doubles(parseResult.GetValue(rotationsOpt) ?? "") is not { Length: > 0 } rotations
                || Doubles(parseResult.GetValue(nebulaOpt) ?? "") is not { Length: > 0 } nebulae
                || Doubles(parseResult.GetValue(lateralOpt) ?? "") is not { } lateral)
            {
                consoleHost.WriteError("--rotations, --nebula and --lateral-ppm take comma separated numbers");
                return 1;
            }
            if (Doubles(parseResult.GetValue(groupHalfLightOpt) ?? "") is not [var halfLightMin, var halfLightMax] || !(halfLightMin > 0) || halfLightMax < halfLightMin
                || Doubles(parseResult.GetValue(groupStarsOpt) ?? "") is not [var groupStarsMin, var groupStarsMax] || groupStarsMin < 0 || groupStarsMax < groupStarsMin
                || Doubles(parseResult.GetValue(groupGlowOpt) ?? "") is not [var groupGlowMin, var groupGlowMax] || !(groupGlowMin > 0) || groupGlowMax < groupGlowMin)
            {
                consoleHost.WriteError("--sub-cluster-half-light, --sub-cluster-stars and --sub-cluster-glow take min,max with 0 <= min <= max (half-light and glow above 0)");
                return 1;
            }
            var optics = ImmutableArray.CreateBuilder<ClusterOptics>();
            foreach (var name in (parseResult.GetValue(opticsOpt) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!Enum.TryParse<ClusterOptics>(name, ignoreCase: true, out var o))
                {
                    consoleHost.WriteError($"--optics: '{name}' is none of plain, measured, lateral");
                    return 1;
                }
                optics.Add(o);
            }
            var spec = new SyntheticClusterSpec(size, at.X, at.Y, 0.0,
                parseResult.GetValue(clusterStarsOpt), parseResult.GetValue(coreOpt), parseResult.GetValue(tidalOpt), parseResult.GetValue(fieldDensityOpt),
                parseResult.GetValue(saturatedOpt), parseResult.GetValue(glowShareOpt), parseResult.GetValue(glowSlopeOpt),
                0.0, nebulaAt.Item1, nebulaAt.Item2, ClusterOptics.Plain, lateral, parseResult.GetValue(seedOpt),
                // The optional tail by name, so a reordering of the record's parameters cannot silently move an option.
                SubClusters: parseResult.GetValue(groupsOpt), SubClusterHalfLightMinPx: halfLightMin, SubClusterHalfLightMaxPx: halfLightMax,
                SubClusterStarsMin: (int)groupStarsMin, SubClusterStarsMax: (int)groupStarsMax, SubClusterGlowMin: groupGlowMin, SubClusterGlowMax: groupGlowMax,
                MinSeparationPx: parseResult.GetValue(minSeparationOpt), NebulaKnots: parseResult.GetValue(nebulaKnotsOpt),
                FaintGrainInTruth: parseResult.GetValue(faintGrainInTruthOpt));
            var run = new SyntheticClusterRun(parseResult.Required(masterOpt), parseResult.Required(plateOpt), parseResult.Required(outOpt), spec,
                optics.ToImmutable(), nebulae, rotations, parseResult.GetValue(poolMarginOpt), parseResult.GetValue(nebulaPlateOpt),
                (int)Math.Round(Math.Log2(Math.Clamp(parseResult.GetValue(nebulaTextureFromOpt), 1, 32))), parseResult.GetValue(nebulaLogNormalOpt));
            var clusterStretch = parseResult.GetValue(clusterStretchOpt);
            if (clusterStretch is not (null or "plate" or "master"))
            {
                consoleHost.WriteError($"--stretch-from {clusterStretch}: give plate or master");
                return 1;
            }
            if (parseResult.GetValue(exportSkiesOpt) is > 0 and var skies)
            {
                if (parseResult.GetValue(exportMaxGroupsOpt) is < 0)
                {
                    consoleHost.WriteError("--export-max-groups takes 0 or more");
                    return 1;
                }
                var result = await SyntheticClusterExport.RunAsync(run, spec.Seed, skies, optics.ToImmutable(), parseResult.GetValue(nebulaShareOpt),
                    parseResult.GetValue(concurrencyOpt), clusterStretch is not "plate", parseResult.GetValue(exportMaxGroupsOpt),
                    new SynchronousProgress<string>(line => consoleHost.WriteScrollable("[synthetic-cluster] " + line)), ct);
                consoleHost.WriteScrollable(
                    $"[synthetic-cluster] {result.Skies} sk(ies) written, {result.Skipped} present; the manifest holds {result.TrainTiles} training and " +
                    $"{result.ValTiles} held-out input tiles in {parseResult.Required(outOpt)}");
                return 0;
            }
            var (scenes, _) = await run.RunAsync(new SynchronousProgress<string>(line => consoleHost.WriteScrollable("[synthetic-cluster] " + line)), ct);
            consoleHost.WriteScrollable($"[synthetic-cluster] {scenes.Length} scene(s) in {parseResult.Required(outOpt)}");
            return 0;
        });
        return command;
    }

    /// <summary>
    /// <c>tianwen dataset plate-masks</c>: R2d's D4 (docs/plans/star-remover-training.md). Beside every draw of a Stars-mode
    /// export, the loss mask that leaves out the sky near the sources the plate itself kept, or with <c>--rule drawn-stars</c>
    /// the one that counts only the stars the draw was given (<see cref="StarRemovalMasks"/>).
    /// </summary>
    private Command BuildPlateMasksCommand()
    {
        var exportOpt = new Option<string>("--export")
        {
            Description = "A Stars-mode export (its injections.jsonl, tiles and noise planes); a draw that has its mask is skipped.",
            Required = true,
        };
        var ruleOpt = new Option<string>("--rule")
        {
            Description = "plate-sources (default): 0 on the sky within two PSF widths of a source the plate kept, 1 elsewhere, by " +
                "starless-eval's own rule. drawn-stars: 1 only where a drawn star's light stands over a quarter of the pixel's noise " +
                "within three PSF widths of the star, and within one PSF width of that light; for draws on a real plate over bright " +
                "nebula, whose plate holds faint stars no finder lists. An export takes one rule while it holds masks: the first " +
                $"run records it ({StarRemovalMasks.RuleFileName}) and a run with the other is refused; with every " +
                $"*{StarRemovalMasks.KeepTileExtension} deleted it takes either.",
            DefaultValueFactory = _ => "plate-sources",
        };
        var command = new Command("plate-masks",
            "Write <tile>.keep.f16 beside every draw of a Stars-mode export, 1 where a pixel counts in the loss, for a trainer's " +
            "--loss-mask or --extra-loss-mask (see --rule).")
        {
            Options = { exportOpt, ruleOpt },
        };
        command.SetAction(async (parseResult, ct) =>
        {
            var export = parseResult.Required(exportOpt);
            var ruleText = parseResult.GetValue(ruleOpt) ?? "plate-sources";
            StarRemovalMasks.Rule? rule = ruleText switch
            {
                "plate-sources" => StarRemovalMasks.Rule.PlateSources,
                "drawn-stars" => StarRemovalMasks.Rule.DrawnStars,
                _ => null,
            };
            if (rule is not { } chosen)
            {
                consoleHost.WriteError($"--rule {ruleText}: give plate-sources or drawn-stars");
                return 1;
            }
            if (await StarRemovalMasks.RefusalAsync(export, chosen, ct) is { } refusal)
            {
                consoleHost.WriteError(refusal);
                return 1;
            }
            var result = await StarRemovalMasks.RunAsync(export, chosen, new SynchronousProgress<string>(line => consoleHost.WriteScrollable(line)), ct);
            consoleHost.WriteScrollable(
                $"[plate-masks] {result.Draws} masks written, {result.Skipped} present; {result.Sources} " +
                $"{(chosen is StarRemovalMasks.Rule.DrawnStars ? "drawn stars" : "plate sources")}; " +
                $"{result.MaskedFraction:P2} of the pixels inside the rim left out");
            return 0;
        });
        return command;
    }

    /// <summary>
    /// <c>tianwen dataset star-shapes</c>: R2s2 (docs/plans/star-remover-training.md). Each named master's real stars against
    /// the stars its field profile draws, per channel, and the wing gain that makes the drawn read as the real
    /// (<see cref="StarShape"/>), for <c>degrade --star-shapes</c>.
    /// </summary>
    private Command BuildStarShapesCommand()
    {
        var bakeOpt = new Option<string>("--bake") { Description = "Dataset bake holding session-masters/.", Required = true };
        var platesOpt = new Option<string>("--plates") { Description = "The starless-plates store (its plates/ hold each catalogue and field profile).", Required = true };
        var sessionsOpt = new Option<string>("--sessions-file")
        {
            Description = "A file of session ids, one a line: the masters to measure.",
            Required = true,
        };
        var outOpt = new Option<string>("--out", "-o") { Description = "The JSON-lines file written; a session already in it is skipped.", Required = true };
        var bandEdgesOpt = new Option<float[]>("--band-edges")
        {
            Description = "The brightness bands' lower edges, by the finder's significance, ascending (default 1000: the one bright band every row " +
                "held before the trend; 20 50 100 200 500 1000 reads down to about 20 sigma, for a brightness trend).",
            AllowMultipleArgumentsPerToken = true,
        };
        var poolByOpt = new Option<string>("--pool-by")
        {
            Description = "What the brightness slope is pooled over once the run is done: none (default; each master keeps its own slope, which " +
                "one band does not have) or camera (each rig's masters' bands fitted together, each master keeping its own level at the bright " +
                "band, the camera read from INSTRUME).",
            DefaultValueFactory = _ => "none",
        };
        var skyBiasOpt = new Option<bool>("--sky-bias")
        {
            Description = "Take the blank sky's bias off each star's light (default: read as R2s2 did, no correction). A brightness trend over the " +
                "faint bands needs it, since uncorrected they read the wrong way.",
        };
        var command = new Command("star-shapes",
            "Measure each master's real stars against the stars the injector draws for it: per channel and brightness band, the " +
            "light 3 to 8 px out per catalogued amplitude and the wing gain at which the drawn star reads as the real one. Opt-in: " +
            "--band-edges below 1000, --sky-bias and --pool-by camera add a per-channel log-gain slope over log significance, pooled per camera, " +
            "by which the drawn wing rises with brightness.")
        {
            Options = { bakeOpt, platesOpt, sessionsOpt, outOpt, bandEdgesOpt, poolByOpt, skyBiasOpt },
        };
        command.SetAction(async (parseResult, ct) =>
        {
            var sessions = (await File.ReadAllLinesAsync(parseResult.Required(sessionsOpt), ct)).Select(static l => l.Trim()).Where(static l => l.Length > 0).ToArray();
            var edges = parseResult.GetValue(bandEdgesOpt) is { Length: > 0 } given ? ImmutableArray.CreateRange(given.Order()) : default;
            var poolBy = parseResult.GetValue(poolByOpt) ?? "none";
            if (!poolBy.Equals("camera", StringComparison.OrdinalIgnoreCase) && !poolBy.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                consoleHost.WriteScrollable($"[star-shapes] --pool-by takes camera or none, not '{poolBy}'");
                return 1;
            }
            var options = new StarShapeRun.Options(edges, poolBy.Equals("camera", StringComparison.OrdinalIgnoreCase), parseResult.GetValue(skyBiasOpt));
            var result = await StarShapeRun.RunAsync(parseResult.Required(bakeOpt), parseResult.Required(platesOpt), sessions, parseResult.Required(outOpt),
                options, logger, new SynchronousProgress<string>(line => consoleHost.WriteScrollable(line)), ct);
            consoleHost.WriteScrollable($"[star-shapes] {result.Measured} measured, {result.Present} present, {result.Missing} without a master, catalogue or profile");
            return 0;
        });
        return command;
    }

    /// <summary>
    /// <c>tianwen dataset degrade</c>: the shared degradation exporter
    /// (docs/plans/model-training-roadmap.md section 1 item 3). It reads a bake's RETAINED LINEAR
    /// masters plus its P0 manifest, degrades each cell in linear units, and writes a cache whose
    /// manifest is P0-shaped, so the trainer's <c>--prepare</c> reads it with no change: slot 0 is the
    /// clean target, slots 1..8 are independent degradations of it.
    ///
    /// <para>A separate command from <c>build</c> because it needs no archive, no calibration and no
    /// registration: the expensive half already happened and its output is on disk.</para>
    /// </summary>
    private Command BuildDegradeCommand()
    {
        var bakeOpt = new Option<string>("--bake")
        {
            Description = "Dataset bake to read: it must hold tiles-manifest.jsonl and session-masters/.",
            Required = true,
        };
        var outOpt = new Option<string>("--out", "-o")
        {
            Description = "Where the degraded cache is written. Must not be the bake itself.",
            Required = true,
        };
        var modeOpt = new Option<string>("--mode")
        {
            Description = "noise (denoiser E1: inject noise only), blur (deconvolver E2: PSF blur, then noise) or stars " +
                          "(star remover R1: stars injected into each session's starless plate; needs --plates).",
            DefaultValueFactory = _ => "noise",
        };
        var shapeOpt = new Option<string>("--shape")
        {
            Description = "white (uncorrelated) or warped (correlated by a bilinear resample, as a registered stack's noise is). The H2 arms.",
            DefaultValueFactory = _ => "white",
        };
        var drawsOpt = new Option<int>("--draws")
        {
            Description = "Degraded draws per cell. Eight fills the trainer's sub slots.",
            DefaultValueFactory = _ => 8,
        };
        var cellsOpt = new Option<int>("--cells")
        {
            Description = "Cells per session, in canonical order, or 0 for every cell the bake has.",
            DefaultValueFactory = _ => 300,
        };
        var sessionsOpt = new Option<int>("--sessions")
        {
            Description = "Cap on sessions (0 = all). A smoke export is a handful.",
            DefaultValueFactory = _ => 0,
        };
        var seedOpt = new Option<int>("--seed")
        {
            Description = "Base seed; every (session, cell, draw) derives its own from it.",
            DefaultValueFactory = _ => 1,
        };
        var warpSigmaOpt = new Option<double>("--warp-sigma")
        {
            Description = "Warped shape only: extra per-realisation smoothing in pixels, standing in for a " +
                          "resampling kernel wider than bilinear. Calibrate it with --measure-shape against " +
                          "the bake's own real pairs; 0 is bilinear alone.",
            DefaultValueFactory = _ => 0d,
        };
        var warpSigmaDrizzleOpt = new Option<double?>("--warp-sigma-drizzle")
        {
            Description = "Warped shape only: the smoothing for a session whose master is a Bayer drizzle (its STRATEGY " +
                          "card), in place of --warp-sigma. A drizzled master's noise is less correlated than a demosaiced " +
                          "one's (half pairs 0.31-0.33 against 0.45 band1/band0, E16b): 0 matches it where 0.5 matches the other.",
        };
        var warpSigmaMonoOpt = new Option<double?>("--warp-sigma-mono")
        {
            Description = "Warped shape only: the smoothing for a session whose master is mono (one channel), in place of " +
                          "--warp-sigma. Default 0, measured 2026-10-04 on seven mono sessions' half pairs (#1243): band1/band0 " +
                          "0.313 injected against 0.290 real, where the demosaiced 0.5 gave 0.435. A mono master's noise is the " +
                          "registration's warp on a near white field, neither a demosaic's nor a drizzle's.",
            DefaultValueFactory = _ => 0d,
        };
        var warpSigmaMaxOpt = new Option<double>("--warp-sigma-max")
        {
            Description = "Warped shape only: when above --warp-sigma, each draw takes its smoothing uniform " +
                          "between the two, so one export spans a RANGE of noise shapes (a pool of many sensors " +
                          "and stacking paths is not one shape). The row records each draw's value. 0 keeps one.",
            DefaultValueFactory = _ => 0d,
        };
        var whiteFractionOpt = new Option<double>("--white-fraction")
        {
            Description = "Warped shape only: the probability that a draw is white noise instead. 0 keeps " +
                          "every draw warped.",
            DefaultValueFactory = _ => 0d,
        };
        var maxBlurRatioOpt = new Option<double>("--max-blur-ratio")
        {
            Description = "Blur mode only: cap each draw at this multiple of the CELL'S OWN measured width, " +
                          "on top of --max-extra-fwhm. Default 2.0, from E1's oracle ceiling: past 2x blur even " +
                          "a deconvolution handed the exact kernel leaves the star about 1.6x too wide, so " +
                          "drawing there teaches a problem nothing can solve. 1.0 or less disables it.",
            DefaultValueFactory = _ => 2.0,
        };
        var minBlurRatioOpt = new Option<double>("--min-blur-ratio")
        {
            Description = "Blur mode only: draw each cell's blur as a RATIO of its own measured width, log-uniform " +
                          "from this to --max-blur-ratio, and solve the kernel width that realises it as sampled " +
                          "(a nominal 1 px kernel blurs like 0.6 to 0.8 px, a 0.5 px one hardly at all). Default " +
                          "1.05. 1.0 or less, or a cell with no measured width, draws the added width in pixels " +
                          "(0.5 to 4 px) instead, as before; those pixel bounds still clamp the solved width.",
            DefaultValueFactory = _ => 1.05,
        };
        var estimateKernelsOpt = new Option<bool>("--estimate-kernels")
        {
            Description = "Blur mode only: run the estimator step on every draw (the profile fit on the linear " +
                          "clean and degraded cells' green planes, width by composition, shape from the degraded " +
                          "fit) and write its kernel on the row beside the drawn kernel's effective width; the " +
                          "unrolled operator trains on it. Two detections and two fits per draw.",
        };
        var estimateWindowOpt = new Option<int>("--estimate-window")
        {
            Description = "With --estimate-kernels: the square window, in pixels and centred on the cell, the estimator " +
                          "reads. A 256 px cell holds about 17 stars where the fit needs 40. Default 1024.",
            DefaultValueFactory = _ => 1024,
        };
        var perChannelOpt = new Option<bool>("--per-channel-kernels")
        {
            Description = "Blur mode only: draw a SEPARATE kernel per channel, its width scaled by the " +
                          "archive's measured channel ratio (blue 1.32x green, red 1.00x) and its beta from " +
                          "that channel's own fitted relation, instead of one shared kernel. This is H3's " +
                          "arm: a shared kernel drives the blue/green width ratio toward 1 as the blur " +
                          "grows, which is channel structure the archive does not show.",
        };
        var forceOpt = new Option<bool>("--force")
        {
            Description = "Re-export sessions already present in degradations.jsonl.",
        };
        var measureOpt = new Option<bool>("--measure-shape")
        {
            Description = "After exporting, measure band1/band0 of the injected draws and of the bake's own " +
                          "real sub and half-master pairs with the same code, which is the only way the numbers compare.",
        };
        var sessionFilterOpt = SessionSubstringOption("Case-insensitive substring of the session id (repeatable); only matching sessions are " +
                                                      "exported. Names an arm's pool without exporting the whole bake.");
        var noiseAnchorOpt = new Option<string>("--noise-anchor")
        {
            Description = "What the injected noise is anchored on: sub-mad (each cell on its own subs' tile MAD, channel " +
                          "0's calibration for every channel; every export up to E16a), master-calibration (each session on " +
                          "its master's own recorded per-channel calibration; E16b), sub-calibrations (each cell on its subs' " +
                          "recorded calibrations, which misses a master's scale and a drizzle's depth) or half-pairs (each " +
                          "session on its half pairs' scatter over quiet sky; only sessions the bake halved). Default sub-mad, " +
                          "master-calibration for --mode stars (the only one it takes).",
        };
        var extraCellsOpt = new Option<string>("--extra-cells")
        {
            Description = "A cell list (tianwen dataset bright-cells) exported beside each session's seeded sample; " +
                          "the sample does not change, so every cell of the same export without the list is here byte for byte.",
        };
        var listedOnlyOpt = new Option<bool>("--listed-only")
        {
            Description = "With --extra-cells: export each session's listed cells and no sample, how a session joins an " +
                          "arm for its bright cells alone. A session with none listed is skipped.",
        };
        var platesOpt = new Option<string>("--plates")
        {
            Description = "--mode stars: a tianwen dataset starless-plates output, whose plates/ holds each session's starless " +
                          "plate and catalogue. A session without one is skipped.",
        };
        var bigStarPlatesOpt = new Option<string>("--big-star-plates")
        {
            Description = "--background real: a classical plate store (laid out as --plates is). Each big clipped top of a master gets a right " +
                          "target where a plate takes its core: this export's plate where it does, this store's where only it does, out to " +
                          "where the chosen plate starts keeping halo. Writes <tile>.bigstar.f16 planes and big-star-targets.jsonl; off by default, " +
                          "and without it every output byte is as before (#2738).",
        };
        var bigStarCoreShareOpt = new Option<double?>("--big-star-core-share")
        {
            Description = "With --big-star-plates: a plate takes a star's core when it leaves under this share of the master's light in the 0 to 8 px ring (default 0.05).",
        };
        var bigStarHaloShareOpt = new Option<double?>("--big-star-halo-share")
        {
            Description = "With --big-star-plates: the disc stops at the first 4 px ring past the core where the chosen plate leaves more than this share (default 0.1).",
        };
        var placementOpt = new Option<string>("--placement")
        {
            Description = "--mode stars: random (default; uniform, at least 3 FWHM from every subtracted site), anywhere (#1241, with " +
                          "--background synthetic or repaired: uniform with no distance kept, so a crowded field's stars stand as evenly as the " +
                          "photo's and are not squeezed into the gaps between its sites) or at-site (on the plate's subtracted sites: " +
                          "H3's control, run once).",
            DefaultValueFactory = _ => "random",
        };
        var profileOpt = new Option<string>("--profile")
        {
            Description = "--mode stars: field (default; the plate builder's own profile, its Moffat and residual table, the one " +
                          "every catalogued amplitude was fitted with), moffat (each channel's FWHM and beta from the PSF store) or " +
                          "gaussian (the PSF store's FWHM: H2's arm).",
            DefaultValueFactory = _ => "field",
        };
        var saturatedFractionOpt = new Option<double>("--saturated-fraction")
        {
            Description = "--mode stars: the chance a draw gains one saturated star beyond the cell's own count.",
            DefaultValueFactory = _ => DatasetDegradationExporter.DefaultSaturatedFraction,
        };
        var psfStoreOpt = new Option<string>("--psf-store")
        {
            Description = "--mode stars: the PSF store the per-channel profiles come from; default the bake's stats/psf-sessions.jsonl.",
        };
        var repairedMaxFillOpt = new Option<double?>("--repaired-max-fill")
        {
            Description = "--background repaired: a cell more of whose truth than this share (0 to 1) was filled is never picked; " +
                          "the session's cells are picked again from the rest (a crowded field's cell is mostly fill). Default: no limit.",
        };
        var photoTilesOpt = new Option<bool>("--photo-tiles")
        {
            Description = "Stars mode: beside each truth, the stacked master itself at the cell, stars and all, through the same stretch " +
                          "(x<X>_y<Y>_master.photo.f16), so the training board's review shows the drawn stars against the photo's. The trainer reads none.",
        };
        var backgroundOpt = new Option<string>("--background")
        {
            Description = "--mode stars: plate (default; inject into the starless plate), synthetic (R2d's background: the plate's " +
                          "coarse scales, synthetic fine ones to its own local signal, the master's noise, and knots the target keeps) " +
                          "repaired (#2288: the plate itself, every scale kept, repaired only at the stars its builder subtracted, each as far as its light reaches, and at the point sources it still holds, never inside a catalogued galaxy (read with --catalogue) that covers no more than half the frame (a larger one, the Magellanic Clouds, protects nothing); takes everything synthetic draws onto its background, not its texture or knots) or real (real pairs: nothing is drawn; a cell's one draw is the master's own cell with its real stars, the " +
                          "target the plate's, and beside the draw its loss mask, 1 inside the plate builder's subtracted footprint away " +
                          "from the sources it kept and from its saturated stars. A trainer reads it with --extra-cache and " +
                          "--extra-loss-mask. --draws is 1, and no option that shapes a drawn star, a background or the noise is taken).",
            DefaultValueFactory = _ => "plate",
        };
        var nebulaKnotsOpt = new Option<bool>("--nebula-knots")
        {
            Description = "--background synthetic: the knots drawn as a nebula's, where the plate's fine scales hold signal, a few times " +
                          "its RMS, at its colour (R2e; default: D3's, three a cell at 5 to 200 noise sigma).",
        };
        var degradeSteerOpt = new Option<string?>("--steer")
        {
            Description = "--background synthetic: R2e's steered texture, strength,exponent[,wander[,fine]] (synthetic-background's --steer; " +
                          "default: the isotropic texture R2d's arm B was taught on).",
        };
        var brightKnotsWideOpt = new Option<bool>("--bright-knots-wide")
        {
            Description = "--background synthetic: a knot under 2.5 PSF widths across peaks under 20 sigma, so only a wide knot is " +
                          "bright and nothing kept looks like a bright star (R2d's knots test).",
        };
        var keptCoresOpt = new Option<bool>("--kept-cores")
        {
            Description = "--background synthetic or repaired: 15 % of the cells hold a bright galaxy-like core, 200 to 6,000 noise sigma and 2.5 to 6 " +
                          "PSF widths across over a broad bulge, in a redder star's colour, kept in the target so a remover learns to keep " +
                          "it (#1658, sized from M31's nucleus), from a stream of its own.",
        };
        var keepNucleiOpt = new Option<string>("--keep-nuclei")
        {
            Description = "--background synthetic or real: a nuclei list (tianwen dataset galaxy-nuclei). About each listed catalogued " +
                          "galaxy nucleus the light the truth lacks against the master (a ring median, so a star there stays taken) is " +
                          "put back, so the target keeps the nucleus as the input holds it (#1658). A session the list does not name " +
                          "exports as without it. Pair it with that command's --cells-out as --extra-cells, so the cells holding the " +
                          "nuclei are exported.",
        };
        var burntCoresOpt = new Option<double?>("--burnt-cores")
        {
            Description = "--background synthetic or repaired (#2642): this share of the cells, in (0, 1], holds a burnt-out emission core: the cell's " +
                          "own nebula, smoothed at 2 PSF widths, added back inside a window of 3 to 12 PSF widths about its brightest " +
                          "pixel (5 noise sigma or more, else no core) until its first channel stands 0.5 to 3 times that channel's clip " +
                          "(each channel's brightest master pixel), then the whole cell clipped per channel as a stack clips it, so the " +
                          "target keeps the clipped core and the stars on it clip with it. A cell that holds a kept core (--kept-cores) " +
                          "or a listed nucleus (--keep-nuclei) draws none, so with either the share that burns is that much lower. From a " +
                          "stream of its own; recorded per draw in injections.jsonl (Burnt). Off by default.",
        };
        var measureInjectionOpt = new Option<bool>("--measure-injection")
        {
            Description = "--mode stars: read every draw's injected stars back (fitted FWHM and beta, saturated plateaus and edges " +
                          "against the master's own, placement) and write a row per session to injection-measures.jsonl.",
        };
        var measureZeroPointOpt = new Option<bool>("--measure-zero-point")
        {
            Description = "--mode stars --catalogue (#2740): read-only. For each selected session, read its master, the plate's absent ring, " +
                          "the field FWHM, the unit divisor and the catalogue scene as the export does, and say one line: the session, its " +
                          "zero point or none, the stars read, the scatter, the count each test removed (outside V 6 to 10.5, near the edge, " +
                          "crowded, absent or non-finite, saturated, flux not positive), the FWHM and each channel's frame maximum. " +
                          "Writes no tile and no manifest (--out is still given and is left untouched).",
        };
        var starLobesOpt = new Option<bool>("--star-lobes")
        {
            Description = "--mode stars: draw a real star whole, the second-pass rows the plate builder fitted within 2 FWHM of it " +
                          "carried beside it at their own offsets and amplitudes, instead of each drawn as a star of its own (R2k). " +
                          "Not with --star-colours-from-bright, which would recolour them.",
        };
        var starSubsOpt = new Option<bool>("--star-subs")
        {
            Description = "--mode stars: render every injected star as the stack of 8 virtual subs a saturated one is made of " +
                          "(their amplitude, width and offset scatter), so an unsaturated star carries the profile jitter a real " +
                          "master's star does beyond its shot noise, instead of its exact profile (R2m).",
        };
        var channelRelationsOpt = new Option<string>("--channel-relations")
        {
            Description = "--mode stars with --profile field: a file of session ids, one a line, whose field profiles in --plates " +
                          "measure how real masters' channels differ (each channel's width and wing-to-core light against the " +
                          "channels' mean); every draw of a cell takes one of them at random, from a stream of its own, its " +
                          "stars' widths and wings moved onto it with the master's own mean kept (R2s2).",
        };
        var starShapesOpt = new Option<string>("--star-shapes")
        {
            Description = "--mode stars with --profile field: a tianwen dataset star-shapes file; each master's stars are drawn at " +
                          "the per-channel wing gains its own real stars of the same brightness were measured to need (R2s2). " +
                          "Every session needs its row. Not with --channel-relations.",
        };
        var clampWingRelationsOpt = new Option<bool>("--clamp-wing-relations")
        {
            Description = "--star-shapes: hold every drawn star's channel wing relation (each channel's 3 to 8 px light over its core, as a " +
                          "ratio to green's) inside the envelope the real masters of the star-shapes file span, a channel outside it " +
                          "having its wing gain moved to the nearest edge; a brightness trend moves each channel on its own and " +
                          "can leave every real master's relation (R2s: Andromeda's blue). Draws no random number; the stars moved " +
                          "are counted in each injections.jsonl row's WingClamped. Not with --channel-wing-cut or --chromatic-width.",
        };
        var outerHaloOpt = new Option<string>("--outer-halo")
        {
            Description = "--mode stars (#1870): a halo-profiles.json (training/star-removal/domain/halo_profile.py); every injected star " +
                          "gets a second, wide, faint Moffat under its profile, fitted per rig (the master's camera) to that file's " +
                          "LINEAR clipped-star profiles over 4 to 40 px and scaled with the star's amplitude. A rig the file lacks " +
                          "draws none, said once. Recorded per star in injections.jsonl (OuterHalo). Off by default.",
        };
        var saturatedOwnShareOpt = new Option<bool>("--saturated-own-share")
        {
            Description = "--mode stars: draw each site saturated at the master's own share of saturated catalogue sites (a real " +
                          "master's clipped stars count as sites and otherwise come back unsaturated), beside --saturated-fraction's " +
                          "extra star. Off by default.",
        };
        var saturatedMeasuredOpt = new Option<bool>("--saturated-measured")
        {
            Description = "--mode stars: draw every saturated star as its master shows it: at the amplitude matching its own light 3 to 5 px " +
                          "out (a clipped star's catalogued amplitude is a wing fit the clip inflates) with its own radial residual to 30 px " +
                          "as its halo, on the round profile it was measured against and clipped only in the channels its own light says " +
                          "it clipped. A measured star keeps that shape whatever the cell's other star options ask (--star-beta, " +
                          "--star-beta-draw, --chromatic-width, --star-shapes, the wing clamp): they move the other stars. Off by default.",
        };
        var brightMeasuredOpt = new Option<bool>("--bright-measured")
        {
            Description = "--mode stars (#2192): draw every eligible unsaturated bright star as its master shows it: measured against the " +
                          "field profile on its own core (the catalogued amplitude and the field's wings misjudge a bright star that is not " +
                          "clipped), drawn round with its own radial halo table. Each such star is marked Measured in injections.jsonl. " +
                          "A session where fewer than 20 stars measure draws as without it, and the log says so. Off by default.",
        };
        var saturatedByLevelOpt = new Option<bool>("--saturated-by-level")
        {
            Description = "--mode stars (#1241): a star the plate builder flagged saturated is drawn as one only where its core comes near the " +
                          "master's own burnt-out level (half of the fifth brightest flagged core). The builder flags by shape, and most of " +
                          "what it flags on some masters are ordinary bright stars, which drawn as burnt out are flat grey discs; they are " +
                          "drawn as unsaturated stars at the amplitude their core shows. The log says how many. With --saturated-measured " +
                          "a burnt-out star's halo also never drops a ring of it to the sky (coloured dots in its disc), only falls outward " +
                          "and fades out at its end (hard-edged rings round it). Off by default.",
        };
        var noiseAsRecordedOpt = new Option<bool>("--noise-as-recorded")
        {
            Description = "--mode stars (#1786): draw at each master's recorded noise level as it is, as every export before 2026-11-19 " +
                          "did. By default the level is held to what the session's starless plate reads, per channel: the record is " +
                          "read off the master with its stars in, which in a crowded field overstates the noise between the stars " +
                          "(1.11 to 1.17 times on the Lobster master). The bounded level is the noise draw's, the injection floor's, a " +
                          "star's significance's and the conditioning plane's; a synthetic background's knots and kept cores and the " +
                          "faint stars' cap keep the recorded level. The log and each row's PlateNoiseRatio carry the ratio. A " +
                          "plate that cannot be read, or reads under half its master, keeps the recorded level. With --noise-scale " +
                          "the level is not bounded (it stays comparable with the earlier noise-scale exports).",
        };
        var haloOverPlateOpt = new Option<bool>("--halo-over-plate")
        {
            Description = "--mode stars, with --saturated-measured and without --outer-halo: also draw the halo the starless plate keeps " +
                          "round a saturated star (the classical remover leaves a star's outer halo in the plate, so a measurement of " +
                          "the master less the plate never sees it): a measured star gains the session's median of it per amplitude, " +
                          "to 45 px, and every other star draws the session's whole halo, coming in from 8 to 14 px. A session with fewer than eight " +
                          "measured stars whose 60 px stamp lies in the frame draws as without it, and the log says so. Off by default.",
        };
        var channelWingCutOpt = new Option<double?>("--channel-wing-cut")
        {
            Description = "--mode stars: the weakest wing, as a factor of the master's own, that half the draws of a cell give one " +
                          "channel of every star, the channel drawn at random and the factor log-uniform up to 1, from a stream of " +
                          "its own (R2v: one channel falling off faster than any training master's does). Not with --channel-relations.",
        };
        var chromaticWidthOpt = new Option<double?>("--chromatic-width")
        {
            Description = "--mode stars: every injected star's channels but red drawn at this many times red's width, in [0.25, 4] " +
                          "(the SMC's causal check: its L-eNhance stars are 1.23 times wider in green and blue than in red). Draws no " +
                          "random number, so the stars keep their places, brightness and colour; each star's widths are in " +
                          "injections.jsonl (FwhmPx). Not with --channel-relations, --channel-wing-cut or --clamp-wing-relations. Off by default.",
        };
        var starBetaOpt = new Option<double?>("--star-beta")
        {
            Description = "--mode stars: every injected star's channels drawn at this Moffat beta, their FWHM kept, in [1.1, 20] " +
                          "(#1947, the SMC's wing check: its L-eNhance night fits beta 1.4 to 1.7 where the training stars' median is " +
                          "3.8). Draws no random number, so the stars keep their places, brightness and colour; each star's beta is in " +
                          "injections.jsonl (Beta). Not with --channel-relations or --channel-wing-cut. Off by default.",
        };
        var starBetaDrawOpt = new Option<string?>("--star-beta-draw")
        {
            Description = "--mode stars: share,low,high[,spread]: that share of the cells, in (0, 1], drawn with every star at one Moffat beta " +
                          "uniform in [low, high] (each in [1.1, 20]), on any plate (#1947, R3i: a heavy-winged star told by itself, not " +
                          "by its session). A spread in [1, 4] draws such a cell's red and blue betas each at a factor of its green's, " +
                          "log-uniform in [1/spread, spread] (M42's blue sits at 2.64 times its green); 1 or none holds the channels at one. " +
                          "From each draw's own stream, so the stars keep their places, brightness and colour; each " +
                          "star's beta is in injections.jsonl (Beta). Not with --star-beta, --channel-relations or --channel-wing-cut. " +
                          "Off by default.",
        };
        var starBetaFromPhotosOpt = new Option<bool>("--star-beta-from-photos")
        {
            Description = "With --star-beta-draw share,low,high (#1241): a held cell's red, green and blue betas are one real photo's together, " +
                          "one of the five colour masters of the plates store whose green lies nearest the beta drawn from the range, in place " +
                          "of a spread that draws each apart and makes green stars no photo holds. The bake's held-out sessions give none. Off by default.",
        };
        var grainFromSensorOpt = new Option<bool>("--grain-from-sensor")
        {
            Description = "--mode stars (#1241): draw a demosaiced colour master's noise the way its stack made it, white on the sensor's mosaic at " +
                          "the session's own noise per colour, then demosaiced, shifted and averaged, so red and blue are smoother than green as in " +
                          "a photo, in place of --warp-sigma's one smoothing. Drizzled and mono masters keep theirs, and so does a session baked since " +
                          "VNG's noise floor was fixed (recipe 5, #2785), whose demosaic is another one. Needs --shape warped; not with " +
                          "--channel-noise-correlation or --channel-noise-structure. Off by default.",
        };
        var coloursFromBrightOpt = new Option<bool>("--star-colours-from-bright")
        {
            Description = "--mode stars (#1241): a catalogued star under 30 sigma, whose three channels were each fitted mostly to noise, or one found " +
                          "only in what a brighter neighbour's subtraction left, is drawn " +
                          "in the colour of a well measured star of the same master, at its own light, so no tile holds the tiny pink, red and " +
                          "green stars that noise made. Not with --star-lobes, whose lobes are such neighbours. Off by default.",
        };
        var giantStarsOpt = new Option<string?>("--giant-stars")
        {
            Description = "--mode stars (#2292): share[,minTop,maxTop]: that share of the draws, in [0, 1], gains one giant saturated star (0: only " +
                          "where --reflection-nebulae stands one at a nebula's centre), its " +
                          "flat top minTop to maxTop px in radius (default 6 to 24, log-uniform) with a shoulder and a far wing carried unbroken to the tile's farthest pixel, " +
                          "in the colour of one of the master's saturated stars and clipped at the master's own saturation in every " +
                          "channel; its centre at least 16 px inside the tile. Drawn on the cell's background, so the clean tile is that " +
                          "background whole; from a stream of its own, so the draw's other stars, background and noise are what they are " +
                          "without it. Its injections.jsonl row says Giant. Spikes only with --star-spikes. Off by default.",
        };
        var giantChromaticOpt = new Option<bool>("--giant-chromatic")
        {
            Description = "With --giant-stars (R14): each channel's far wing falls at its own exponent, green and blue slower than red, " +
                          "so the giant's halo grows bluer outward as a real star's does (shifts measured on the training sessions' " +
                          "listed saturated stars, Antares 2024-05-28 and lambda Cen 2026-02-20). From a stream of its own.",
        };
        var giantTopFromSessionOpt = new Option<double?>("--giant-top-from-session")
        {
            Description = "With --giant-stars: each session's giants take their flat tops from its own largest real top (read off the master " +
                          "over its catalogued saturated stars) up to this factor (at least 1; 1.5 is the default suggestion) times it, in " +
                          "place of one 6 to 24 px range for every session, whose giants were up to 15 times wider than anything most frames hold.",
        };
        var giantPedestalOpt = new Option<bool>("--giant-pedestal")
        {
            Description = "With --giant-stars (R14): a pedestal under the giant's far wing, a flat skirt of 0.001 to 0.006 of the clip out " +
                          "to 2 to 5 top radii, taken in the truth as the rest of the star is. From a stream of its own.",
        };
        var giantOnPlainOpt = new Option<bool>("--giant-on-plain")
        {
            Description = "With --giant-stars (R14): a giant of the share stands on the faintest ground among its tries, so its whole " +
                          "halo is seen taken with nothing round it to keep. Not with --giant-on-nebula.",
        };
        var starSpikesOpt = new Option<bool>("--star-spikes")
        {
            Description = "--mode stars (R14): diffraction spikes at the angle each session's own brightest saturated stars show, drawn on " +
                          "its saturated stars and giants (four spikes, their light three top radii out 0.002 to 0.02 of the clip) and " +
                          "taken in the truth; a session whose stars show none draws none. From streams of their own; each star's " +
                          "spikes are in its injections.jsonl row (Spikes).",
        };
        var starSpikeAngleOpt = new Option<double?>("--star-spike-angle")
        {
            Description = "With --star-spikes (R14): every session's spikes at this angle, degrees from +x, in place of the one its own " +
                          "bright stars show; for a rig whose spider is known.",
        };
        var spikesByOpticsOpt = new Option<bool>("--spikes-by-optics")
        {
            Description = "--mode stars (#2739): each session's spikes follow its optics: its master's TELESCOP says a reflector (the SW " +
                          "Quattro 8, SWQ8: four-vane spikes), a camera lens (no TELESCOP, or the Samyang 135: iris rays) or neither (a refractor, " +
                          "an unlisted telescope: none). One angle for the whole session (its bright stars' reading, else --optics's, else one drawn " +
                          "once), carried by a share of its saturated stars (top 4 px or more) and giants (--spike-share). Not with --star-spikes " +
                          "or --star-spike-angle. Off by default: an export without it is what it was.",
        };
        var giantsListedBySizeOpt = new Option<bool>("--giants-listed-by-size")
        {
            Description = "--mode stars with --catalogue and --giant-stars (#2739): a giant is listed in its draw's catalogue at the V a real star of " +
                          "its clipped top size has on its session (a per-session fit of top size against V on the master's own catalogued " +
                          "saturated stars), not at the V of its unclipped light, which is far brighter than any real star with that top. Rows " +
                          "then carry TopPx and ListedV. Off by default: an export without it is what it was.",
        };
        var burntCoreStarOpt = new Option<bool>("--burnt-core-star")
        {
            Description = "--mode stars with --burnt-cores, --giant-stars, --spikes-by-optics, --catalogue and --giants-listed-by-size (#2739): every " +
                          "draw of a cell with a burnt core also holds one big clipped star (the giants' shape ranges, streams of its own) beside the " +
                          "core, off it and off ground over half its clip, spiked by the session's optics always, listed in the catalogue at the V a " +
                          "real star of its top has, so the net sees the core to keep and the star to take side by side. Rows say BesideBurnt. Off " +
                          "by default: an export without it is what it was.",
        };
        var opticsOpt = new Option<string[]>("--optics")
        {
            Description = "With --spikes-by-optics (repeatable): session-filter=reflector|lens[blades]|none[@angleDeg], the session whose id holds " +
                          "the filter (as --session matches) takes that kind in place of its TELESCOP's, at that angle where given; " +
                          "lens8 is a lens of eight aperture blades, lens alone of nine. " +
                          "The first filter that names a session wins.",
            AllowMultipleArgumentsPerToken = false,
        };
        var spikesAsMeasuredOpt = new Option<bool>("--spikes-as-measured")
        {
            Description = "With --spikes-by-optics (#1241): every burnt-out star and giant with a top of 4 px or more carries its optics' rays, as every " +
                          "such star of the archive's photos does, with the light and shape measured on them: a spider's four thin spikes, a wide lens's eight " +
                          "broad fans, the Samyang 135's eighteen. A lens of 50 mm or less has eight blades, a longer one nine, and a master that names no " +
                          "telescope is a lens up to 135 mm and draws none past it (#2761); --optics says otherwise. Not with --spike-share. Off by default.",
        };
        var spikeShareOpt = new Option<string?>("--spike-share")
        {
            Description = "With --spikes-by-optics: min,max: each session draws its share of stars that carry spikes once, uniform in " +
                          "[min, max], fractions in (0, 1]. Default 0.10,0.20.",
        };
        var reflectionOffsetOpt = new Option<string?>("--reflection-offset")
        {
            Description = "With --reflection-nebulae (R14): min,max: the nebula lit from a place min to max of its scales from its star " +
                          "(uniform, in [0, 4]), so a glow falling from the star's own centre is always the star's; the level is still " +
                          "the one drawn 40 px from the star. Recorded per nebula (LightX, LightY). Off: lit from the star, as R12 drew it.",
        };
        var reflectionWideColourOpt = new Option<bool>("--reflection-wide-colour")
        {
            Description = "With --reflection-nebulae (R14): the nebula's red and green over blue drawn from 0.25 to 1.6 and 0.5 to 1.3, " +
                          "blue through neutral to brown, so blue round a star does not mean keep it.",
        };
        var reflectionThroughPsfOpt = new Option<bool>("--reflection-through-psf")
        {
            Description = "With --reflection-nebulae (#2794): the nebula blurred by the width of the session's own stars, as the telescope and " +
                          "the air blur everything in a photo. Off: its detail goes down to single pixels, finer than any photo's.",
        };
        var maxFieldSwellingOpt = new Option<double?>("--max-field-swelling")
        {
            Description = "--mode stars (#2824): each night's field profile drawn alone read against its own faint stars (significance " +
                          "5 to 30) on the master, one fitter for both, logged in the file log; a night whose ratio is over this is refused, " +
                          "named (its profile was fitted on swollen bright stars, and every drawn star would be as wide). Only the wide side is refused: " +
                          "a night drawn too narrow is read in the log and left to the per-night correction. Off by default.",
        };
        var starWidthSpreadOpt = new Option<string?>("--star-width-spread")
        {
            Description = "--mode stars (#2824): sigma,widest: each plain and faint drawn star at a width of its own, its field width times a " +
                          "log-normal factor of that sigma (in (0, 0.5]) held within [1/widest, widest] (widest under 1.6, the narrowest knot), " +
                          "the same for its colours, its light kept. A real frame's stars span about 0.87 to 1.20 times its median width, where " +
                          "every star of a tile was drawn at one. From a stream of its own, so the stars keep their places, brightness and " +
                          "colours; each star's widths are in injections.jsonl (FwhmPx). Off by default.",
        };
        var giantAureoleOpt = new Option<string?>("--giant-aureole")
        {
            Description = "With --giant-stars (R11): betaMin,betaMax,at3Min,at3Max: the giant's far wing, its Moffat exponent drawn uniform " +
                          "in [betaMin, betaMax] and its light at three top radii over the clip log-uniform in [at3Min, at3Max]. The " +
                          "default, 0.5,1.3,0.001,0.08, is R10's, bracketed on ring medians that on the Pleiades hold Merope's " +
                          "reflection nebula; R11 draws 1.0,1.8,0.001,0.02, which brackets the halo of the listed stars with the " +
                          "least nebula and stays under every nebula star's rings from 22 px out.",
        };
        var giantOnNebulaOpt = new Option<bool>("--giant-on-nebula")
        {
            Description = "With --giant-stars (R11): a giant's centre is the brightest background among its tries rather than the " +
                          "first, so it stands in the cell's nebula where the cell has one and the truth keeps that nebula round it. " +
                          "The tries take the same numbers of the giant's stream either way.",
        };
        var reflectionNebulaeOpt = new Option<double?>("--reflection-nebulae")
        {
            Description = "With --background synthetic or repaired and --giant-stars (M45): this share of the cells, in (0, 1], has a nebula lit " +
                          "by a star added round a centre, kept in the target, and every draw of the cell a giant at that centre: " +
                          "a bright star whose glow is taken while the nebula round it stays. From a stream of its own; off by default.",
        };
        var syntheticGalaxiesOpt = new Option<double?>("--synthetic-galaxies")
        {
            Description = "With --background synthetic or repaired (R14): this share of the cells, in (0, 1], holds a galaxy 40 to 300 px across " +
                          "with structure (a nucleus 2 to 4 PSF widths across, a bulge, a disc with spiral arms and dust lanes, an optional " +
                          "bar, and knots 1.5 to 4 PSF widths across along the arms only), 50 to 2,000 noise sigma at its centre in a " +
                          "redder star's colour, kept whole in the target so a remover learns that a structured source wider than a star " +
                          "is not one. A cell with a kept core or a listed nucleus draws none; a cell with a galaxy draws no burnt core and " +
                          "no reflection nebula. From a stream of its own; recorded per draw in injections.jsonl (Galaxy). Off by default.",
        };
        var galaxyPeakMaxOpt = new Option<double?>("--galaxy-peak-max")
        {
            Description = "With --synthetic-galaxies (#2207): the brightest galaxy centre, in noise sigma, over 50; the centre is " +
                          "log-uniform from 50 to this. Up to a kept core's 6,000, a core as bright as M31's nucleus (6,127) is drawn " +
                          "inside a galaxy's body rather than alone. Unset, every galaxy is drawn as before, up to 2,000.",
        };
        var noiseScaleOpt = new Option<double?>("--noise-scale")
        {
            Description = "--mode stars: every plate cell carried at this many times the master's noise, as if stacked from " +
                          "1/scale^2 of its frames, in (1, 16] (#1947, the SMC's noise check: its sky is about four times smoother than " +
                          "the training tiles'). The clean tile and every draw carry the same added noise; the stars, their render and " +
                          "the stretch are as without it. Recorded per row (NoiseScale). Not with --background synthetic. Off by default.",
        };
        var channelNoiseCorrelationOpt = new Option<bool>("--channel-noise-correlation")
        {
            Description = "--mode stars: draw the noise (the stars' own, and the synthetic background's) with the correlation between " +
                          "channels the master's noise has, measured robustly on its starless plate, each channel's spatial " +
                          "correlation kept; nothing else a draw takes moves (Synthetics S4).",
        };
        var channelNoiseStructureOpt = new Option<bool>("--channel-noise-structure")
        {
            Description = "--mode stars: as --channel-noise-correlation, but the shared part is drawn with the master's spatial " +
                          "cross-structure: each pair's correlation at every offset up to two pixels, measured on its starless plate, " +
                          "fitted by kernels over one shared field drawn from a stream of its own, each channel keeping unit variance " +
                          "and its own pooled (horizontal plus vertical) lag-1, not per axis (Synthetics S4b, #1781). Not with --channel-noise-correlation.",
        };
        var stretchFromOpt = new Option<string?>("--stretch-from")
        {
            Description = "--mode stars: whose parameters both halves of a pair are stretched with: master (the default, the " +
                          "master's own, as inference stretches it, #1776) or plate (the plan's H6, as every export before " +
                          "synth11; the plate's minimum sits in its deepest subtraction holes). Each session logs the slope ratio " +
                          "between the two at the sky.",
        };
        var blackPointSigmaOpt = new Option<double?>(BlackPointOption.Name)
        {
            Description = "--mode stars (#2309): set each channel's black point this many sky-noise sigma under its median, " +
                          "not at its minimum (one pixel, which lay 8 to 228 sky sigma under the sky across the store's " +
                          "masters). The sky noise is the 20th percentile over 64 px blocks of each block's neighbour-difference " +
                          "sigma. Every row records the depth, and a model trained on the export has to state it in its " +
                          "contract (stretchBlackPointSigma), so that the remover stretches a frame the same way. Without it " +
                          "the black point is the minimum, as every export before 2026-11-21 wrote.",
        };
        var blackPointQuantileOpt = new Option<double?>("--black-point-quantile")
        {
            Description = "--mode stars (R11, #2309): set each channel's black point at this quantile of its pixels (1e-5 in R11), " +
                          "the minimum's rule with the frame's few darkest pixels left out: one pit in a star set the comet frame's " +
                          "green black point 209 sky sigma under its sky where red's lay at 34, and at 1e-5 the three lie at 25. " +
                          "Every row records it, and a model trained on the export states it in its contract " +
                          "(stretchBlackPointQuantile). With --black-point-sigma it bounds the depth (#2870): each channel's black " +
                          "point is the depth's unless this quantile less three sky sigma lies lower, so fewer than this share of a " +
                          "channel's pixels clip (the depth alone clipped real dark sky to zero on deep stacks with a gradient: 94 % " +
                          "of Running Chicken 2026-02-20's truths held zeros); at 1e-3 the board's eleven sessions clip 2e-7 to 3e-4.",
        };
        var stretchWellCoveredOpt = new Option<bool>("--stretch-well-covered")
        {
            Description = "Every mode (the owner's rule of 2026-12-07): read each master's unit range and stretch statistics (black " +
                          "point, median and, with --black-point-sigma, the sky noise; in stars mode the plate's and the master's) over " +
                          "its well-covered area alone (its coverage sidecar's crop, else the autocrop estimate) and keep only " +
                          "cells inside it. On the eval bake a thin-covered border pixel set the black point in 53 of 54 channels. " +
                          "Every row records it, and a model trained on the export states it in its contract (stretchWellCovered). " +
                          "Without it every statistic reads the whole covered frame, as every export before wrote.",
        };

        var faintStarsOpt = new Option<string?>("--faint-stars")
        {
            Description = "<floor>[,<cap>]: --mode stars on --background synthetic or repaired: fit each master's luminosity function to its own " +
                          "catalogue from 10 to 300 sigma and add, from a stream of its own, the stars the catalogue lacks under its " +
                          "detection limit down to the floor's significance (S2; 3 is the reviewed floor, at least 2), each a point " +
                          "source of its own, until a tile's light under 5 sigma, the catalogue's own included, reaches the cap in " +
                          "the sky's sigma (0.1 by default, the owner's, 2026-10-23).",
        };

        var contextPxOpt = new Option<int?>("--context-px")
        {
            Description = "With --background synthetic and --context-down (R15, #2702): draw every cell over the window of this many " +
                          "pixels round its tile (1024 in R15), at full resolution, and cut the tile from the window's middle, so tile and " +
                          "context share one draw. What a cell draws once (kept cores, galaxies, burnt cores, reflection nebulae, giants) " +
                          "and the tile's own stars are placed in the tile as without the option, their light reaching into the window; " +
                          "the background, knots, noise and the stars round the tile fill the window. Beside each draw write " +
                          "<stem>.ctx.f16 (its channels, the window's block mean, " +
                          "window/down px square) and <stem>.ctx.sigma.f16 (its conditioning plane's), by the runner's own rule. Each " +
                          "draw's manifest row says ContextPx and ContextDown. A cell takes about the window's area over the tile's " +
                          "longer to draw (16 times at 1024 px). Off by default.",
        };
        var contextDownOpt = new Option<int?>("--context-down")
        {
            Description = "With --context-px: how many times down the window is taken by block mean (4 in R15).",
        };
        var catalogueOpt = new Option<bool>("--catalogue")
        {
            Description = "--mode stars (R16, #2713): beside each draw write <stem>.cat.f16, its catalogue planes (4 x tile x tile " +
                          "fp16: solved, catalogued stars to V 11 as cones by magnitude, galaxy extents with the nucleus marked, " +
                          "nebulae by type), drawn by the runner's own renderer from the embedded Tycho-2 and OpenNGC through the " +
                          "master's plate solution. A real pair's are its master's; a synthetic draw's are what a catalogue would list " +
                          "for it (its stars by the master's zero point, with drops, jitter and the catalogue's completeness; burnt and " +
                          "kept cores never). An unsolved master's draws get blank planes. Each draw's manifest row says CatalogueVersion " +
                          "and CatalogueSolved. Off by default.",
        };

        var cellsAtOnceOpt = new Option<int>("--cells-at-once")
        {
            Description = "--mode stars: how many of a session's cells are made at once (default: half the cores). Each cell " +
                          "draws from seeds of its own and the rows are gathered in the cells' order, so the export is the same, " +
                          "byte for byte, at any value; only the time changes. 1 makes them one at a time. With " +
                          "--measure-injection always one at a time.",
            DefaultValueFactory = _ => Math.Max(1, Environment.ProcessorCount / 2),
        };

        var command = new Command("degrade",
            "Export degraded/clean training pairs from a bake's retained linear masters: inject noise " +
            "(denoiser) or blur then noise (deconvolver), through the P0 export path so both sides share one domain.")
        {
            Options = { bakeOpt, outOpt, modeOpt, shapeOpt, drawsOpt, cellsOpt, sessionsOpt, sessionFilterOpt, seedOpt, warpSigmaOpt, warpSigmaDrizzleOpt, warpSigmaMonoOpt, warpSigmaMaxOpt, whiteFractionOpt, minBlurRatioOpt, maxBlurRatioOpt, estimateKernelsOpt, estimateWindowOpt, perChannelOpt, forceOpt, measureOpt, noiseAnchorOpt, extraCellsOpt, listedOnlyOpt, platesOpt, bigStarPlatesOpt, bigStarCoreShareOpt, bigStarHaloShareOpt, placementOpt, profileOpt, saturatedFractionOpt, psfStoreOpt, measureInjectionOpt, backgroundOpt, repairedMaxFillOpt, giantTopFromSessionOpt, photoTilesOpt, brightKnotsWideOpt, nebulaKnotsOpt, degradeSteerOpt, starLobesOpt, starSubsOpt, channelRelationsOpt, starShapesOpt, clampWingRelationsOpt, outerHaloOpt, saturatedOwnShareOpt, saturatedMeasuredOpt, brightMeasuredOpt, saturatedByLevelOpt, haloOverPlateOpt, noiseAsRecordedOpt, channelWingCutOpt, chromaticWidthOpt, starBetaOpt, starBetaDrawOpt, starBetaFromPhotosOpt, coloursFromBrightOpt, grainFromSensorOpt, giantStarsOpt, giantAureoleOpt, giantOnNebulaOpt, giantChromaticOpt, giantPedestalOpt, giantOnPlainOpt, starSpikesOpt, starSpikeAngleOpt, spikesByOpticsOpt, giantsListedBySizeOpt, burntCoreStarOpt, opticsOpt, spikesAsMeasuredOpt, spikeShareOpt, reflectionNebulaeOpt, reflectionOffsetOpt, reflectionWideColourOpt, reflectionThroughPsfOpt, maxFieldSwellingOpt, starWidthSpreadOpt, syntheticGalaxiesOpt, galaxyPeakMaxOpt, noiseScaleOpt, keptCoresOpt, burntCoresOpt, keepNucleiOpt, channelNoiseCorrelationOpt, channelNoiseStructureOpt, faintStarsOpt, stretchFromOpt, blackPointSigmaOpt, blackPointQuantileOpt, stretchWellCoveredOpt, cellsAtOnceOpt, contextPxOpt, contextDownOpt, catalogueOpt, measureZeroPointOpt },
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var modeText = parseResult.GetValue(modeOpt) ?? "noise";
            if (!Enum.TryParse<DatasetDegradationExporter.DegradationMode>(modeText, ignoreCase: true, out var mode))
            {
                consoleHost.WriteError($"--mode must be noise, blur or stars, got '{modeText}'");
                return 1;
            }
            var plates = parseResult.GetValue(platesOpt);
            if (mode == DatasetDegradationExporter.DegradationMode.Stars && plates is null)
            {
                consoleHost.WriteError("--mode stars injects into starless plates; pass --plates (a tianwen dataset starless-plates output)");
                return 1;
            }
            var placementText = (parseResult.GetValue(placementOpt) ?? "random").Replace("-", "", StringComparison.Ordinal);
            if (!Enum.TryParse<InjectionPlacement>(placementText, ignoreCase: true, out var placement))
            {
                consoleHost.WriteError($"--placement must be random, anywhere or at-site, got '{parseResult.GetValue(placementOpt)}'");
                return 1;
            }
            var profileText = parseResult.GetValue(profileOpt) ?? "field";
            if (!Enum.TryParse<StarProfileFamily>(profileText, ignoreCase: true, out var profile))
            {
                consoleHost.WriteError($"--profile must be field, moffat or gaussian, got '{profileText}'");
                return 1;
            }
            var backgroundText = parseResult.GetValue(backgroundOpt) ?? "plate";
            if (backgroundText is not ("plate" or "synthetic" or "repaired" or "real"))
            {
                consoleHost.WriteError($"--background must be plate, synthetic, repaired or real, got '{backgroundText}'");
                return 1;
            }
            var realPairs = backgroundText == "real";
            // What is drawn onto R2d's background (cores, nebulae, galaxies, faint stars, a context) is drawn onto a repaired
            // plate alike (#2288); only the texture and its knots are the synthetic background's own.
            var drawnOnto = backgroundText is "synthetic" or "repaired";
            if (realPairs && mode != DatasetDegradationExporter.DegradationMode.Stars)
            {
                consoleHost.WriteError("--background real exports real pairs against starless plates; it needs --mode stars");
                return 1;
            }
            // A real pair has one draw; the option's default is the drawn exports' eight, so only a number typed is checked.
            var draws = realPairs && parseResult.GetResult(drawsOpt) is not { Implicit: false } ? 1 : parseResult.GetValue(drawsOpt);
            var brightKnotsWide = parseResult.GetValue(brightKnotsWideOpt);
            var nebulaKnots = parseResult.GetValue(nebulaKnotsOpt);
            if ((brightKnotsWide || nebulaKnots) && backgroundText != "synthetic")
            {
                consoleHost.WriteError("--bright-knots-wide and --nebula-knots shape the synthetic background's knots; they need --background synthetic");
                return 1;
            }
            var keptCores = parseResult.GetValue(keptCoresOpt);
            if (keptCores && !drawnOnto)
            {
                consoleHost.WriteError("--kept-cores draws into the synthetic background; it needs --background synthetic or repaired");
                return 1;
            }
            var burntCores = parseResult.GetValue(burntCoresOpt);
            if (burntCores is { } burntShare)
            {
                if (!drawnOnto)
                {
                    consoleHost.WriteError("--burnt-cores raises the synthetic background's own nebula; it needs --background synthetic or repaired");
                    return 1;
                }
                if (!BurntCores.IsShare(burntShare))
                {
                    consoleHost.WriteError($"--burnt-cores {burntShare}: the share of cells is in (0, 1]");
                    return 1;
                }
            }
            SyntheticBackground.Steering? degradeSteering = null;
            if (parseResult.GetValue(degradeSteerOpt) is { } degradeSteerText)
            {
                if (backgroundText != "synthetic")
                {
                    consoleHost.WriteError("--steer shapes the synthetic background's texture; it needs --background synthetic");
                    return 1;
                }
                if (ParseSteer(degradeSteerText, out var steerError) is not { } parsed)
                {
                    consoleHost.WriteError(steerError);
                    return 1;
                }
                degradeSteering = parsed;
            }
            var saturatedFraction = parseResult.GetValue(saturatedFractionOpt);
            if (saturatedFraction is < 0 or > 1)
            {
                consoleHost.WriteError($"--saturated-fraction must be in [0, 1], got {saturatedFraction}");
                return 1;
            }
            var shapeText = parseResult.GetValue(shapeOpt) ?? "white";
            if (!Enum.TryParse<DatasetDegradationExporter.NoiseShape>(shapeText, ignoreCase: true, out var shape))
            {
                consoleHost.WriteError($"--shape must be white or warped, got '{shapeText}'");
                return 1;
            }
            var whiteFraction = parseResult.GetValue(whiteFractionOpt);
            var warpSigmaMax = parseResult.GetValue(warpSigmaMaxOpt);
            if (whiteFraction is < 0 or > 1 || warpSigmaMax < 0)
            {
                consoleHost.WriteError($"--white-fraction must be in [0, 1] and --warp-sigma-max non-negative, got {whiteFraction} and {warpSigmaMax}");
                return 1;
            }
            if ((whiteFraction > 0 || warpSigmaMax > 0) && shape != DatasetDegradationExporter.NoiseShape.Warped)
            {
                consoleHost.WriteError("--white-fraction and --warp-sigma-max vary a WARPED export's shape; pass --shape warped");
                return 1;
            }
            var anchorText = (parseResult.GetValue(noiseAnchorOpt)
                ?? (mode == DatasetDegradationExporter.DegradationMode.Stars ? "master-calibration" : "sub-mad")).Replace("-", "", StringComparison.Ordinal);
            if (!Enum.TryParse<DatasetDegradationExporter.NoiseAnchorKind>(anchorText, ignoreCase: true, out var noiseAnchor))
            {
                consoleHost.WriteError($"--noise-anchor must be sub-mad, master-calibration, sub-calibrations or half-pairs, got '{parseResult.GetValue(noiseAnchorOpt)}'");
                return 1;
            }
            var extraCells = parseResult.GetValue(extraCellsOpt);
            if (extraCells is not null && !File.Exists(extraCells))
            {
                consoleHost.WriteError($"--extra-cells: no list at {extraCells}");
                return 1;
            }
            var listedOnly = parseResult.GetValue(listedOnlyOpt);
            if (listedOnly && extraCells is null)
            {
                consoleHost.WriteError("--listed-only exports the cells --extra-cells lists; pass a list");
                return 1;
            }
            var starLobes = parseResult.GetValue(starLobesOpt);
            var photoTiles = parseResult.GetValue(photoTilesOpt);
            if (photoTiles && mode != DatasetDegradationExporter.DegradationMode.Stars)
            {
                consoleHost.WriteError("--photo-tiles writes the photo beside a drawn-stars truth; it needs --mode stars");
                return 1;
            }
            if (starLobes && mode != DatasetDegradationExporter.DegradationMode.Stars)
            {
                consoleHost.WriteError("--star-lobes shapes the injected stars; it needs --mode stars");
                return 1;
            }
            var starSubs = parseResult.GetValue(starSubsOpt);
            if (starSubs && mode != DatasetDegradationExporter.DegradationMode.Stars)
            {
                consoleHost.WriteError("--star-subs shapes the injected stars; it needs --mode stars");
                return 1;
            }
            string[]? relationSessions = null;
            if (parseResult.GetValue(channelRelationsOpt) is { } relationsFile)
            {
                if (mode != DatasetDegradationExporter.DegradationMode.Stars || profile != StarProfileFamily.Field)
                {
                    consoleHost.WriteError("--channel-relations moves the injected stars' field profiles; it needs --mode stars and --profile field");
                    return 1;
                }
                relationSessions = [.. (await File.ReadAllLinesAsync(relationsFile, ct)).Select(static l => l.Trim()).Where(static l => l.Length > 0)];
                if (relationSessions.Length == 0)
                {
                    consoleHost.WriteError($"--channel-relations: {relationsFile} names no session");
                    return 1;
                }
            }
            var starShapes = parseResult.GetValue(starShapesOpt);
            if (starShapes is not null && (mode != DatasetDegradationExporter.DegradationMode.Stars || profile != StarProfileFamily.Field))
            {
                consoleHost.WriteError("--star-shapes calibrates the injected stars' field profiles; it needs --mode stars and --profile field");
                return 1;
            }
            if (starShapes is not null && relationSessions is not null)
            {
                consoleHost.WriteError("--star-shapes and --channel-relations are two arms; give one");
                return 1;
            }
            var clampWingRelations = parseResult.GetValue(clampWingRelationsOpt);
            if (clampWingRelations && starShapes is null)
            {
                consoleHost.WriteError("--clamp-wing-relations reads its envelope off the star-shapes file; it needs --star-shapes");
                return 1;
            }
            if (parseResult.GetValue(outerHaloOpt) is { } outerHaloFile
                && (mode != DatasetDegradationExporter.DegradationMode.Stars || !File.Exists(outerHaloFile)))
            {
                consoleHost.WriteError("--outer-halo draws the injected stars' halo; it needs --mode stars and an existing halo-profiles.json");
                return 1;
            }
            if (parseResult.GetValue(saturatedOwnShareOpt) && mode != DatasetDegradationExporter.DegradationMode.Stars)
            {
                consoleHost.WriteError("--saturated-own-share draws injected stars; it needs --mode stars");
                return 1;
            }
            if (parseResult.GetValue(saturatedMeasuredOpt) && mode != DatasetDegradationExporter.DegradationMode.Stars)
            {
                consoleHost.WriteError("--saturated-measured draws injected stars; it needs --mode stars");
                return 1;
            }
            if (parseResult.GetValue(brightMeasuredOpt) && mode != DatasetDegradationExporter.DegradationMode.Stars)
            {
                consoleHost.WriteError("--bright-measured draws injected stars; it needs --mode stars");
                return 1;
            }
            // A repaired plate (#2288) holds none of its builder's patches either: every inpainted star is refilled with the plate's grain.
            if (placement == InjectionPlacement.Anywhere && (mode != DatasetDegradationExporter.DegradationMode.Stars || parseResult.GetValue(backgroundOpt) is not ("synthetic" or "repaired")))
            {
                consoleHost.WriteError("--placement anywhere puts stars where the plate was repaired; it needs --mode stars --background synthetic or repaired");
                return 1;
            }
            if (parseResult.GetValue(saturatedByLevelOpt) && mode != DatasetDegradationExporter.DegradationMode.Stars)
            {
                consoleHost.WriteError("--saturated-by-level draws injected stars; it needs --mode stars");
                return 1;
            }
            if (parseResult.GetValue(coloursFromBrightOpt) && mode != DatasetDegradationExporter.DegradationMode.Stars)
            {
                consoleHost.WriteError("--star-colours-from-bright colours injected stars; it needs --mode stars");
                return 1;
            }
            if (parseResult.GetValue(grainFromSensorOpt) && mode != DatasetDegradationExporter.DegradationMode.Stars)
            {
                consoleHost.WriteError("--grain-from-sensor draws the noise of injected stars and synthetic backgrounds; it needs --mode stars");
                return 1;
            }
            if (parseResult.GetValue(grainFromSensorOpt) && (shape != DatasetDegradationExporter.NoiseShape.Warped
                || parseResult.GetValue(channelNoiseCorrelationOpt) || parseResult.GetValue(channelNoiseStructureOpt)))
            {
                consoleHost.WriteError("--grain-from-sensor takes the warped shape's place and already carries what its colours share; " +
                    "it needs --shape warped, without --channel-noise-correlation or --channel-noise-structure");
                return 1;
            }
            if (parseResult.GetValue(coloursFromBrightOpt) && parseResult.GetValue(starLobesOpt))
            {
                consoleHost.WriteError("--star-colours-from-bright recolours the second-pass stars --star-lobes draws as part of their bright star; give one");
                return 1;
            }
            if (parseResult.GetValue(noiseAsRecordedOpt) && mode != DatasetDegradationExporter.DegradationMode.Stars)
            {
                consoleHost.WriteError("--noise-as-recorded is about a stars export's noise level; it needs --mode stars");
                return 1;
            }
            if (parseResult.GetValue(haloOverPlateOpt) && (!parseResult.GetValue(saturatedMeasuredOpt) || parseResult.GetValue(outerHaloOpt) is not null))
            {
                consoleHost.WriteError("--halo-over-plate is read off the measured saturated stars and is the outer halo; it needs --saturated-measured and no --outer-halo");
                return 1;
            }
            var channelWingCut = parseResult.GetValue(channelWingCutOpt);
            var chromaticWidth = parseResult.GetValue(chromaticWidthOpt);
            if (StarArmConflict(clampWingRelations, channelWingCut is not null, chromaticWidth is not null, relationSessions is not null) is { } armConflict)
            {
                consoleHost.WriteError(armConflict);
                return 1;
            }
            if (channelWingCut is { } minFactor)
            {
                if (mode != DatasetDegradationExporter.DegradationMode.Stars)
                {
                    consoleHost.WriteError("--channel-wing-cut weakens injected stars' wings; it needs --mode stars");
                    return 1;
                }
                if (!(minFactor > 0 && minFactor <= 1))
                {
                    consoleHost.WriteError($"--channel-wing-cut {minFactor}: the weakest wing is a factor in (0, 1]");
                    return 1;
                }
            }
            if (chromaticWidth is { } ratio)
            {
                if (mode != DatasetDegradationExporter.DegradationMode.Stars)
                {
                    consoleHost.WriteError("--chromatic-width sets injected stars' channel widths; it needs --mode stars");
                    return 1;
                }
                if (!ChromaticWidth.IsRatio(ratio))
                {
                    consoleHost.WriteError($"--chromatic-width {ratio}: the ratio is in [0.25, 4]");
                    return 1;
                }
            }
            StarBetaDraw? starBetaDraw = null;
            if (parseResult.GetValue(starBetaDrawOpt) is { } betaDrawText)
            {
                var parts = betaDrawText.Split(',', StringSplitOptions.TrimEntries);
                var channelSpread = 1.0;
                if (parts.Length is not (3 or 4)
                    || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var share)
                    || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var low)
                    || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var high)
                    || (parts.Length == 4 && !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out channelSpread))
                    || !StarBetaDraw.IsDraw(share, low, high, channelSpread))
                {
                    consoleHost.WriteError($"--star-beta-draw takes share,low,high[,spread] with a share in (0, 1], betas low <= high in [1.1, 20] and a channel spread in [1, 4], got '{betaDrawText}'");
                    return 1;
                }
                if (mode != DatasetDegradationExporter.DegradationMode.Stars)
                {
                    consoleHost.WriteError("--star-beta-draw sets injected stars' wings; it needs --mode stars");
                    return 1;
                }
                if (parseResult.GetValue(starBetaOpt) is not null || relationSessions is not null || channelWingCut is not null || clampWingRelations)
                {
                    consoleHost.WriteError("--star-beta-draw and --star-beta, --channel-relations, --channel-wing-cut or --clamp-wing-relations are two arms; give one");
                    return 1;
                }
                starBetaDraw = new StarBetaDraw(share, low, high, channelSpread);
            }
            if (parseResult.GetValue(starBetaFromPhotosOpt) && starBetaDraw is not { ChannelSpread: 1.0 })
            {
                consoleHost.WriteError("--star-beta-from-photos takes a held cell's betas from a photo; it needs --star-beta-draw share,low,high, with no spread");
                return 1;
            }
            GiantStarDraw? giantStars = null;
            if (parseResult.GetValue(giantStarsOpt) is { } giantText)
            {
                if (GiantStarDraw.TryParse(giantText) is not { } giantDraw)
                {
                    consoleHost.WriteError($"--giant-stars takes share[,minTop,maxTop] with a share in [0, 1] and top radii min <= max in [2, 64] px, got '{giantText}'");
                    return 1;
                }
                if (mode != DatasetDegradationExporter.DegradationMode.Stars)
                {
                    consoleHost.WriteError("--giant-stars draws injected stars; it needs --mode stars");
                    return 1;
                }
                giantStars = giantDraw;
            }
            if (parseResult.GetValue(giantAureoleOpt) is { } aureoleText)
            {
                if (giantStars is null)
                {
                    consoleHost.WriteError("--giant-aureole shapes the giants of --giant-stars; give that too");
                    return 1;
                }
                if (GiantStarDraw.TryParseAureole(aureoleText) is not { } aureole)
                {
                    consoleHost.WriteError($"--giant-aureole takes betaMin,betaMax,at3Min,at3Max with exponents min <= max in (0, 10] and light min <= max in (0, 1), got '{aureoleText}'");
                    return 1;
                }
                giantStars = giantStars with { AureoleBetaRange = aureole.Beta, AureoleAt3TopRange = aureole.At3 };
            }
            if (parseResult.GetValue(giantOnNebulaOpt))
            {
                if (giantStars is null)
                {
                    consoleHost.WriteError("--giant-on-nebula places the giants of --giant-stars; give that too");
                    return 1;
                }
                giantStars = giantStars with { OnBrightestBackground = true };
            }
            foreach (var (opt, name, apply) in new (Option<bool> Opt, string Name, Func<GiantStarDraw, GiantStarDraw> Apply)[]
            {
                (giantChromaticOpt, "--giant-chromatic", static g => g with { Chromatic = true }),
                (giantPedestalOpt, "--giant-pedestal", static g => g with { Pedestal = true }),
                (giantOnPlainOpt, "--giant-on-plain", static g => g with { OnFaintestBackground = true }),
            })
            {
                if (!parseResult.GetValue(opt))
                {
                    continue;
                }
                if (giantStars is null)
                {
                    consoleHost.WriteError($"{name} shapes the giants of --giant-stars; give that too");
                    return 1;
                }
                giantStars = apply(giantStars);
            }
            if (giantStars is { OnBrightestBackground: true, OnFaintestBackground: true })
            {
                consoleHost.WriteError("--giant-on-nebula and --giant-on-plain place a giant on the brightest ground and on the faintest; give one");
                return 1;
            }
            var starSpikes = parseResult.GetValue(starSpikesOpt);
            if (starSpikes && mode != DatasetDegradationExporter.DegradationMode.Stars)
            {
                consoleHost.WriteError("--star-spikes draws on injected stars; it needs --mode stars");
                return 1;
            }
            var starSpikeAngle = parseResult.GetValue(starSpikeAngleOpt);
            if (starSpikeAngle is { } spikeAngleDeg && (!starSpikes || !double.IsFinite(spikeAngleDeg)))
            {
                consoleHost.WriteError("--star-spike-angle sets the angle of --star-spikes; give that too, and a finite angle");
                return 1;
            }
            var spikesByOptics = parseResult.GetValue(spikesByOpticsOpt);
            var opticsTexts = parseResult.GetValue(opticsOpt) ?? [];
            var spikeShareText = parseResult.GetValue(spikeShareOpt);
            var spikesAsMeasured = parseResult.GetValue(spikesAsMeasuredOpt);
            if (SpikesByOpticsConflict(spikesByOptics, starSpikes, starSpikeAngle is not null, mode == DatasetDegradationExporter.DegradationMode.Stars,
                opticsTexts.Length > 0 || spikeShareText is not null || spikesAsMeasured) is { } spikesConflict)
            {
                consoleHost.WriteError(spikesConflict);
                return 1;
            }
            var giantsListedBySize = parseResult.GetValue(giantsListedBySizeOpt);
            if (GiantsListedBySizeConflict(giantsListedBySize, parseResult.GetValue(catalogueOpt), giantStars is not null,
                mode == DatasetDegradationExporter.DegradationMode.Stars) is { } listedConflict)
            {
                consoleHost.WriteError(listedConflict);
                return 1;
            }
            var burntCoreStar = parseResult.GetValue(burntCoreStarOpt);
            if (BurntCoreStarConflict(burntCoreStar, burntCores is not null, giantStars is not null, spikesByOptics, parseResult.GetValue(catalogueOpt),
                giantsListedBySize, mode == DatasetDegradationExporter.DegradationMode.Stars) is { } burntStarConflict)
            {
                consoleHost.WriteError(burntStarConflict);
                return 1;
            }
            var opticsOverrides = ImmutableArray.CreateBuilder<SpikeOpticsOverride>();
            foreach (var text in opticsTexts)
            {
                if (!SpikeOpticsOverride.TryParse(text, out var parsedOverride, out var opticsError) || parsedOverride is null)
                {
                    consoleHost.WriteError($"--optics {opticsError}");
                    return 1;
                }
                opticsOverrides.Add(parsedOverride);
            }
            if (SpikesAsMeasuredConflict(spikesAsMeasured, spikeShareText is not null, opticsOverrides.ToImmutable()) is { } measuredConflict)
            {
                consoleHost.WriteError(measuredConflict);
                return 1;
            }
            (double Min, double Max)? spikeShare = null;
            if (spikeShareText is not null)
            {
                var shareParts = spikeShareText.Split(',', StringSplitOptions.TrimEntries);
                if (shareParts.Length != 2
                    || !double.TryParse(shareParts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var shareMin)
                    || !double.TryParse(shareParts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var shareMax)
                    || !SpikesByOptics.IsShareRange((shareMin, shareMax)))
                {
                    consoleHost.WriteError("--spike-share is min,max with 0 < min <= max <= 1");
                    return 1;
                }
                spikeShare = (shareMin, shareMax);
            }
            (double Min, double Max)? reflectionOffset = null;
            if (parseResult.GetValue(reflectionOffsetOpt) is { } offsetText)
            {
                var parts = offsetText.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length != 2
                    || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var offsetMin)
                    || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var offsetMax)
                    || !ReflectionNebulae.IsOffset((offsetMin, offsetMax)))
                {
                    consoleHost.WriteError($"--reflection-offset takes min,max with 0 <= min <= max <= 4 scales, got '{offsetText}'");
                    return 1;
                }
                reflectionOffset = (offsetMin, offsetMax);
            }
            var reflectionWideColour = parseResult.GetValue(reflectionWideColourOpt);
            var reflectionNebulae = parseResult.GetValue(reflectionNebulaeOpt);
            var reflectionThroughPsf = parseResult.GetValue(reflectionThroughPsfOpt);
            var maxFieldSwelling = parseResult.GetValue(maxFieldSwellingOpt);
            if (StarWidthOptionsError(mode, maxFieldSwelling, parseResult.GetValue(starWidthSpreadOpt)) is { } starWidthError)
            {
                consoleHost.WriteError(starWidthError);
                return 1;
            }
            StarWidthSpread? starWidthSpread = null;
            if (parseResult.GetValue(starWidthSpreadOpt) is { } spreadText)
            {
                if (!TryParseStarWidthSpread(spreadText, out starWidthSpread))
                {
                    consoleHost.WriteError($"--star-width-spread is sigma,widest: sigma in (0, 0.5], widest in (1, {StarWidthSpread.NarrowestKnotWidths})");
                    return 1;
                }
            }
            if (maxFieldSwelling is { } swellingBar && !(swellingBar >= 1.0))
            {
                consoleHost.WriteError("--max-field-swelling is a ratio of widths, 1 or more");
                return 1;
            }
            if (ReflectionShapeConflict(reflectionOffset is not null, reflectionWideColour, reflectionThroughPsf, reflectionNebulae is not null) is { } reflectionShapeError)
            {
                consoleHost.WriteError(reflectionShapeError);
                return 1;
            }
            if (giantStars is { Share: 0.0 } && reflectionNebulae is null)
            {
                consoleHost.WriteError("--giant-stars 0 stands giants only in reflection nebulae; give --reflection-nebulae too");
                return 1;
            }
            if (reflectionNebulae is { } reflectionShare)
            {
                if (!drawnOnto || giantStars is null)
                {
                    consoleHost.WriteError("--reflection-nebulae draws a nebula into the synthetic background round a giant; it needs --background synthetic or repaired, and --giant-stars");
                    return 1;
                }
                if (!ReflectionNebulae.IsShare(reflectionShare))
                {
                    consoleHost.WriteError($"--reflection-nebulae {reflectionShare}: the share of cells is in (0, 1]");
                    return 1;
                }
            }
            var syntheticGalaxies = parseResult.GetValue(syntheticGalaxiesOpt);
            if (syntheticGalaxies is { } galaxyShare)
            {
                if (!drawnOnto)
                {
                    consoleHost.WriteError("--synthetic-galaxies draws into the synthetic background; it needs --background synthetic or repaired");
                    return 1;
                }
                if (!SyntheticGalaxies.IsShare(galaxyShare))
                {
                    consoleHost.WriteError($"--synthetic-galaxies {galaxyShare}: the share of cells is in (0, 1]");
                    return 1;
                }
            }
            var galaxyPeakMax = parseResult.GetValue(galaxyPeakMaxOpt);
            if (galaxyPeakMax is { } peakTop)
            {
                if (syntheticGalaxies is null)
                {
                    consoleHost.WriteError("--galaxy-peak-max sets how bright a synthetic galaxy's centre may be; it needs --synthetic-galaxies");
                    return 1;
                }
                if (!SyntheticGalaxies.IsPeakSigmaTop(peakTop))
                {
                    consoleHost.WriteError($"--galaxy-peak-max {peakTop}: the brightest centre is finite and over the faintest, {SyntheticGalaxies.MinPeakSigma} sigma");
                    return 1;
                }
            }
            var cellsAtOnce = parseResult.GetValue(cellsAtOnceOpt);
            if (cellsAtOnce < 1)
            {
                consoleHost.WriteError($"--cells-at-once {cellsAtOnce}: at least 1");
                return 1;
            }
            var starBeta = parseResult.GetValue(starBetaOpt);
            if (starBeta is { } heldBeta)
            {
                if (mode != DatasetDegradationExporter.DegradationMode.Stars)
                {
                    consoleHost.WriteError("--star-beta sets injected stars' wings; it needs --mode stars");
                    return 1;
                }
                if (!StarBeta.IsBeta(heldBeta))
                {
                    consoleHost.WriteError($"--star-beta {heldBeta}: the beta is in [1.1, 20]");
                    return 1;
                }
                if (relationSessions is not null || channelWingCut is not null || clampWingRelations)
                {
                    consoleHost.WriteError("--star-beta and --channel-relations, --channel-wing-cut or --clamp-wing-relations are two arms; give one");
                    return 1;
                }
            }
            var noiseScale = parseResult.GetValue(noiseScaleOpt);
            if (noiseScale is { } scale)
            {
                if (mode != DatasetDegradationExporter.DegradationMode.Stars)
                {
                    consoleHost.WriteError("--noise-scale carries a stars export's plate at more noise; it needs --mode stars");
                    return 1;
                }
                if (!DatasetDegradationExporter.IsNoiseScale(scale))
                {
                    consoleHost.WriteError($"--noise-scale {scale}: the scale is in (1, 16]");
                    return 1;
                }
            }
            var channelNoiseCorrelation = parseResult.GetValue(channelNoiseCorrelationOpt);
            if (channelNoiseCorrelation && mode != DatasetDegradationExporter.DegradationMode.Stars)
            {
                consoleHost.WriteError("--channel-noise-correlation draws the stars mode's noise; it needs --mode stars");
                return 1;
            }
            var channelNoiseStructure = parseResult.GetValue(channelNoiseStructureOpt);
            if (channelNoiseStructure && mode != DatasetDegradationExporter.DegradationMode.Stars)
            {
                consoleHost.WriteError("--channel-noise-structure draws the stars mode's noise; it needs --mode stars");
                return 1;
            }
            if (channelNoiseStructure && channelNoiseCorrelation)
            {
                consoleHost.WriteError("--channel-noise-structure and --channel-noise-correlation are two arms; give one");
                return 1;
            }
            double? faintStars = null;
            var faintCap = LuminosityFunction.DefaultCapSigma;
            if (parseResult.GetValue(faintStarsOpt) is { } faintText)
            {
                var parts = faintText.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length is < 1 or > 2
                    || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var floorValue)
                    || (parts.Length == 2 && !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out faintCap)))
                {
                    consoleHost.WriteError($"--faint-stars {faintText}: give <floor>[,<cap>], both in sigma");
                    return 1;
                }
                if (!(faintCap > 0 && double.IsFinite(faintCap)))
                {
                    consoleHost.WriteError($"--faint-stars {faintText}: the cap is a positive level in sigma");
                    return 1;
                }
                faintStars = floorValue;
            }
            if (faintStars is { } faintFloor)
            {
                if (mode != DatasetDegradationExporter.DegradationMode.Stars || !drawnOnto)
                {
                    consoleHost.WriteError("--faint-stars fills a synthetic background with the stars its catalogue lacks; it needs --mode stars --background synthetic or repaired");
                    return 1;
                }
                if (placement == InjectionPlacement.AtSite)
                {
                    consoleHost.WriteError("--faint-stars places its stars at random; it needs --placement random or anywhere");
                    return 1;
                }
                if (!(faintFloor >= LuminosityFunction.MinFloorSigma && faintFloor < LuminosityFunction.FitLowSigma))
                {
                    consoleHost.WriteError($"--faint-stars {faintFloor}: the floor is in [{LuminosityFunction.MinFloorSigma}, {LuminosityFunction.FitLowSigma}) sigma");
                    return 1;
                }
            }
            var stretchGiven = parseResult.GetValue(stretchFromOpt);
            if (stretchGiven is not (null or "plate" or "master"))
            {
                consoleHost.WriteError($"--stretch-from {stretchGiven}: give plate or master");
                return 1;
            }
            if (stretchGiven is not null && mode != DatasetDegradationExporter.DegradationMode.Stars)
            {
                consoleHost.WriteError($"--stretch-from {stretchGiven} chooses the stars mode's stretch; it needs --mode stars");
                return 1;
            }
            var stretchFrom = stretchGiven ?? "master";
            var blackPointSigma = parseResult.GetValue(blackPointSigmaOpt);
            if (BlackPointOption.Refusal(blackPointSigma, applies: mode == DatasetDegradationExporter.DegradationMode.Stars,
                    needs: "--black-point-sigma sets the stars mode's stretch; it needs --mode stars") is { } blackPointRefusal)
            {
                consoleHost.WriteError(blackPointRefusal);
                return 1;
            }
            var blackPointQuantile = parseResult.GetValue(blackPointQuantileOpt);
            if (blackPointQuantile is { } quantile)
            {
                if (mode != DatasetDegradationExporter.DegradationMode.Stars)
                {
                    consoleHost.WriteError("--black-point-quantile sets the stars mode's stretch; it needs --mode stars");
                    return 1;
                }
                if (!(quantile > 0 && quantile < 0.5))
                {
                    consoleHost.WriteError($"--black-point-quantile {quantile}: a black point's quantile lies in (0, 0.5)");
                    return 1;
                }
            }
            var stretchWellCovered = parseResult.GetValue(stretchWellCoveredOpt);
            if (parseResult.GetValue(giantTopFromSessionOpt) is { } giantTopFactor && (parseResult.GetValue(giantStarsOpt) is null || !(giantTopFactor >= 1.0)))
            {
                consoleHost.WriteError($"--giant-top-from-session {giantTopFactor}: a factor of at least 1 over each session's largest top, with --giant-stars");
                return 1;
            }
            if (parseResult.GetValue(repairedMaxFillOpt) is { } repairedMaxFillValue)
            {
                if (backgroundText != "repaired")
                {
                    consoleHost.WriteError("--repaired-max-fill narrows a repaired plate's cells; it needs --background repaired");
                    return 1;
                }
                if (!(repairedMaxFillValue is > 0 and <= 1))
                {
                    consoleHost.WriteError($"--repaired-max-fill {repairedMaxFillValue}: a share of a cell, in (0, 1]");
                    return 1;
                }
            }

            var options = new DatasetDegradationExporter.Options(
                BakeRoot: parseResult.Required(bakeOpt),
                OutDir: parseResult.Required(outOpt),
                Mode: mode,
                Shape: shape,
                Draws: draws,
                CellsPerSession: parseResult.GetValue(cellsOpt),
                MaxSessions: parseResult.GetValue(sessionsOpt),
                Seed: parseResult.GetValue(seedOpt),
                WarpResampleSigma: parseResult.GetValue(warpSigmaOpt),
                MaxBlurRatio: parseResult.GetValue(maxBlurRatioOpt),
                PerChannelKernels: parseResult.GetValue(perChannelOpt),
                Force: parseResult.GetValue(forceOpt),
                MinBlurRatio: parseResult.GetValue(minBlurRatioOpt),
                EstimateKernels: parseResult.GetValue(estimateKernelsOpt),
                EstimateWindowPx: parseResult.GetValue(estimateWindowOpt),
                SessionFilters: [.. parseResult.GetValue(sessionFilterOpt) ?? []],
                WarpResampleSigmaMax: warpSigmaMax,
                WhiteFraction: whiteFraction,
                NoiseAnchor: noiseAnchor,
                ExtraCellsPath: extraCells,
                ListedCellsOnly: listedOnly,
                DrizzleWarpResampleSigma: parseResult.GetValue(warpSigmaDrizzleOpt),
                PlatesRoot: plates,
                Placement: placement,
                Profile: profile,
                SaturatedFraction: saturatedFraction,
                PsfStorePath: parseResult.GetValue(psfStoreOpt),
                MeasureInjection: parseResult.GetValue(measureInjectionOpt),
                MonoWarpResampleSigma: parseResult.GetValue(warpSigmaMonoOpt),
                SyntheticBackground: drawnOnto,
                RepairedPlate: backgroundText == "repaired",
                RepairedMaxFill: parseResult.GetValue(repairedMaxFillOpt),
                GiantTopFromSession: parseResult.GetValue(giantTopFromSessionOpt),
                PhotoTiles: photoTiles,
                BrightKnotsWide: brightKnotsWide,
                NebulaKnots: nebulaKnots,
                Steering: degradeSteering,
                StarLobes: starLobes,
                StarSubs: starSubs,
                ChannelRelationSessions: relationSessions,
                StarShapesPath: starShapes,
                ChannelWingCut: channelWingCut,
                KeptCores: keptCores,
                ChannelNoiseCorrelation: channelNoiseCorrelation,
                ChannelNoiseStructure: channelNoiseStructure,
                FaintStarFloor: faintStars,
                FaintStarCap: faintCap,
                StretchFromMaster: stretchFrom == "master",
                ClampWingRelations: clampWingRelations,
                OuterHaloPath: parseResult.GetValue(outerHaloOpt),
                ChromaticWidthRatio: chromaticWidth,
                SaturatedAtOwnShare: parseResult.GetValue(saturatedOwnShareOpt),
                SaturatedMeasured: parseResult.GetValue(saturatedMeasuredOpt),
                HaloOverPlate: parseResult.GetValue(haloOverPlateOpt),
                NoiseAsRecorded: parseResult.GetValue(noiseAsRecordedOpt),
                BlackPointSigma: blackPointSigma,
                NoiseScale: noiseScale,
                StarBeta: starBeta,
                StarBetaDraw: starBetaDraw,
                StarBetaFromPhotos: parseResult.GetValue(starBetaFromPhotosOpt),
                ColoursFromBright: parseResult.GetValue(coloursFromBrightOpt),
                GrainFromSensor: parseResult.GetValue(grainFromSensorOpt),
                Say: Say,
                BrightMeasured: parseResult.GetValue(brightMeasuredOpt),
                SaturatedByLevel: parseResult.GetValue(saturatedByLevelOpt),
                RealPairs: realPairs,
                KeepNucleiPath: parseResult.GetValue(keepNucleiOpt),
                GiantStars: giantStars,
                BurntCores: burntCores,
                StretchWellCovered: stretchWellCovered,
                BlackPointQuantile: blackPointQuantile,
                ReflectionNebulae: reflectionNebulae,
                CellsAtOnce: cellsAtOnce,
                SyntheticGalaxies: syntheticGalaxies,
                GalaxyPeakMax: galaxyPeakMax,
                StarSpikes: starSpikes,
                ReflectionOffset: reflectionOffset,
                ReflectionWideColour: reflectionWideColour,
                ReflectionThroughPsf: reflectionThroughPsf,
                MaxFieldSwelling: maxFieldSwelling,
                StarWidthSpread: starWidthSpread,
                StarSpikeAngleDeg: starSpikeAngle,
                SpikesByOptics: spikesByOptics,
                GiantsListedBySize: giantsListedBySize,
                BurntCoreStar: burntCoreStar,
                SpikeOpticsOverrides: opticsOverrides.ToImmutable(),
                SpikeShare: spikeShare,
                SpikesAsMeasured: spikesAsMeasured,
                ContextPx: parseResult.GetValue(contextPxOpt),
                ContextDown: parseResult.GetValue(contextDownOpt),
                Catalogue: parseResult.GetValue(catalogueOpt),
                CatalogueDb: objectDb,
                BigStarPlates: parseResult.GetValue(bigStarPlatesOpt),
                BigStarCoreShare: parseResult.GetValue(bigStarCoreShareOpt),
                BigStarHaloShare: parseResult.GetValue(bigStarHaloShareOpt),
                MeasureZeroPoint: parseResult.GetValue(measureZeroPointOpt));
            if (DatasetDegradationExporter.BigStarRefusal(options) is { } bigStarRefusal)
            {
                consoleHost.WriteError($"--big-star-plates: {bigStarRefusal}");
                return 1;
            }
            if (DatasetDegradationExporter.CatalogueRefusal(options) is { } catalogueRefusal)
            {
                consoleHost.WriteError($"--catalogue: {catalogueRefusal}");
                return 1;
            }
            if (DatasetDegradationExporter.RealPairsRefusal(options) is { } realPairsRefusal)
            {
                consoleHost.WriteError($"--background real: {realPairsRefusal}");
                return 1;
            }
            if (DatasetDegradationExporter.KeepNucleiRefusal(options) is { } nucleiRefusal)
            {
                consoleHost.WriteError($"--keep-nuclei: {nucleiRefusal}");
                return 1;
            }
            if (DatasetDegradationExporter.ContextRefusal(options) is { } contextRefusal)
            {
                consoleHost.WriteError($"--context-px {options.ContextPx?.ToString(CultureInfo.InvariantCulture) ?? "(none)"} --context-down {options.ContextDown?.ToString(CultureInfo.InvariantCulture) ?? "(none)"}: {contextRefusal}");
                return 1;
            }

            // What made the data stands beside it, so that a check can tell its recipe from another's (TrainingDataCheck.ReadOptions).
            await JsonLinesFile.AppendAsync(Path.Combine(options.OutDir, DegradeCommandFileName),
                JsonSerializer.Serialize([.. parseResult.Tokens.Select(static t => t.Value)], DatasetCommandJsonContext.Default.StringArray) + "\n", ct);

            DatasetDegradationExporter.RunResult result;
            try
            {
                result = await DatasetDegradationExporter.RunAsync(options, logger, ct);
            }
            catch (DatasetDegradationExporter.ContextWindowRefusedException refused)
            {
                consoleHost.WriteError($"--context-px {options.ContextPx?.ToString(CultureInfo.InvariantCulture) ?? "(none)"} --context-down {options.ContextDown?.ToString(CultureInfo.InvariantCulture) ?? "(none)"}: {refused.Message}");
                return 1;
            }
            var degraded = result.Sessions.Sum(s => s.DegradedTiles);
            consoleHost.WriteScrollable(
                $"[degrade] {result.Sessions.Length} sessions, {degraded} degraded tiles + {result.Sessions.Sum(s => s.CleanTiles)} clean, " +
                $"skipped {result.Skipped}, failed {result.Failed}; worst clean-tile parity against the bake {result.WorstParity:E1}");

            if (parseResult.GetValue(measureOpt))
            {
                foreach (var m in await DatasetDegradationExporter.MeasureShapeAsync(options.OutDir, options.BakeRoot, cancellationToken: ct))
                {
                    consoleHost.WriteScrollable(
                        $"[degrade] shape {m.Label,-24} pairs {m.Pairs,4}  band0 {m.Band0:E2}  band1 {m.Band1:E2}  band2 {m.Band2:E2}  band1/band0 {m.Ratio:F3}");
                }
            }

            // An export that lost a session is not the data that was asked for, however many others it holds: a chain that went on over a 0
            // trained on it (R14, 15 hours).
            if (result.Failed > 0)
            {
                consoleHost.WriteError($"{result.Failed} of {result.Failed + result.Sessions.Length + result.Skipped} sessions FAILED and are not in {options.OutDir}; the log says why. Run it again once that is put right: the finished ones are kept.");
                return 2;
            }
            return 0;
        });

        return command;
    }

    /// <summary>
    /// Where a verb says its selected sessions (<see cref="SessionFilter.Announce"/>): the console, since a Release build's
    /// console logger shows warnings only and the exporters' logger lines would reach the file log alone.
    /// </summary>
    private void Say(string line) => consoleHost.WriteScrollable(line);

    /// <summary>
    /// A <c>--session</c> of case-insensitive substrings, several per flag: the one declaration for every verb that takes
    /// one, so a value too short to name a session (<see cref="SessionFilter.MinLength"/>) is a parse error naming it on
    /// each (#1778). The exporters check again, for a caller that never met this parser.
    /// </summary>
    private static Option<string[]> SessionSubstringOption(string description)
    {
        var option = new Option<string[]>("--session")
        {
            Description = description + $" A value under {SessionFilter.MinLength} characters is refused.",
            AllowMultipleArgumentsPerToken = true,
        };
        option.Validators.Add(result =>
        {
            if (!SessionFilter.TryValidate(result.GetValueOrDefault<string[]>(), out var error))
            {
                result.AddError(error);
            }
        });
        return option;
    }

    /// <summary>
    /// <c>tianwen dataset bright-cells</c>: lists a bake's bright cells by the one rule (<see cref="DatasetBrightCells"/>),
    /// for the degrade export's <c>--extra-cells</c> and the trainer's prepare, and prints each session's count.
    /// </summary>
    private Command BuildBrightCellsCommand()
    {
        var bakeOpt = new Option<string>("--bake") { Description = "The bake whose P0 cells are read.", Required = true };
        var outOpt = new Option<string>("--out", "-o") { Description = "The cell list to write (x TAB y TAB session id). Omit to count only." };
        var sessionFilterOpt = SessionSubstringOption("Case-insensitive substring of the session id (repeatable). None counts every session of the bake.");
        var perSessionOpt = new Option<int>("--per-session") { Description = "Cells listed per session, seeded and uniform among the bright ones; 0 lists all.", DefaultValueFactory = _ => 0 };
        var seedOpt = new Option<int>("--seed") { Description = "The list's own seed.", DefaultValueFactory = _ => 1 };
        var frameOpt = new Option<string>("--frame")
        {
            Description = "Which stored tile the level is read from: master (the stretch a degraded draw carries; training) " +
                          "or halfmaster_b (the level the scorer bins by; eval).",
            DefaultValueFactory = _ => DatasetTileExporter.FrameMaster,
        };
        var excludeSampleOpt = new Option<int>("--exclude-sample")
        {
            Description = "The --cells of the degrade export the list will join: its seeded sample is left out, so no listed " +
                          "cell is one the export already holds. 0 leaves nothing out.",
            DefaultValueFactory = _ => 0,
        };
        var exportSeedOpt = new Option<int>("--export-seed") { Description = "That export's --seed.", DefaultValueFactory = _ => 1 };
        var command = new Command("bright-cells",
            "List a bake's bright cells (at least 10 percent of a cell's level in [0.45, 0.95), the scorer's low-pass), " +
            "for E16b's training cells and eval cells.")
        {
            Options = { bakeOpt, outOpt, sessionFilterOpt, perSessionOpt, seedOpt, frameOpt, excludeSampleOpt, exportSeedOpt },
        };
        command.SetAction(async (parseResult, ct) =>
        {
            var bake = parseResult.Required(bakeOpt);
            var filters = parseResult.GetValue(sessionFilterOpt) ?? [];
            var perSession = parseResult.GetValue(perSessionOpt);
            var seed = parseResult.GetValue(seedOpt);
            var frame = parseResult.GetValue(frameOpt) ?? DatasetTileExporter.FrameMaster;
            var excludeSample = parseResult.GetValue(excludeSampleOpt);
            var exportSeed = parseResult.GetValue(exportSeedOpt);
            var (listed, counts) = await DatasetDegradationExporter.ListBrightCellsAsync(bake, [.. filters], perSession, seed, frame, excludeSample, exportSeed, logger, ct, Say);
            foreach (var c in counts.OrderByDescending(static c => c.Bright))
            {
                consoleHost.WriteScrollable($"[bright-cells] {c.Bright,4} bright of {c.Cells,4} cells, {c.Listed,4} listed  {c.SessionId}");
            }
            consoleHost.WriteScrollable(
                $"[bright-cells] {listed.Length} cells listed from {counts.Count(static c => c.Listed > 0)} of {counts.Length} sessions");
            if (parseResult.GetValue(outOpt) is { } outPath)
            {
                DatasetCellList.Write(outPath,
                    [$"tianwen dataset bright-cells --bake {bake} --per-session {perSession} --seed {seed} --frame {frame} --exclude-sample {excludeSample} --export-seed {exportSeed}",
                     $"rule: at least {DatasetBrightCells.MinFraction:P0} of a cell's level in [{DatasetBrightCells.Level}, {DatasetBrightCells.Ceiling}), inside a {HalfPairNoise.RimPx} px rim, low-pass {HalfPairNoise.LevelSigmaPx} px",
                     .. filters.Select(static f => $"session filter: {f}")],
                    listed);
                consoleHost.WriteScrollable($"[bright-cells] list: {outPath}");
            }
            return 0;
        });
        return command;
    }

    /// <summary>
    /// <c>tianwen dataset draw-census</c> (#2739): counts an export's drawn saturated stars, giants and burnt-core stars by top
    /// size, listed V, spikes and emission-nebula plane (<see cref="DatasetDrawCensus"/>).
    /// </summary>
    private Command BuildDrawCensusCommand()
    {
        var exportArg = new Argument<string>("export-dir") { Description = "The degrade export (it holds injections.jsonl and the draws' .cat.f16 planes)." };
        var sessionFilterOpt = SessionSubstringOption("Case-insensitive substring of the session id (repeatable). None counts every session.");
        var jsonOpt = new Option<bool>("--json") { Description = "Print the census as JSON." };
        var command = new Command("draw-census",
            "Count an export's drawn saturated stars, giants and burnt-core stars by top size, listed V, spikes and emission-nebula plane.")
        {
            Arguments = { exportArg },
            Options = { sessionFilterOpt, jsonOpt },
        };
        command.SetAction(async (parseResult, ct) =>
        {
            var report = await DatasetDrawCensus.RunAsync(parseResult.GetRequiredValue(exportArg), parseResult.GetValue(sessionFilterOpt) ?? [], ct);
            var text = parseResult.GetValue(jsonOpt) ? DatasetDrawCensus.ToJson(report) : DatasetDrawCensus.Format(report);
            foreach (var line in text.TrimEnd().Split('\n'))
            {
                consoleHost.WriteScrollable(line.TrimEnd('\r'));
            }
            return 0;
        });
        return command;
    }

    /// <summary>
    /// <c>tianwen dataset galaxy-nuclei</c> (#1658): the catalogued galaxies' nuclei on a bake's solved masters
    /// (<see cref="DatasetDegradationExporter.ListGalaxyNucleiAsync"/>), written as the nuclei list the degrade export's
    /// <c>--keep-nuclei</c> reads and the cell list its <c>--extra-cells</c> and a trainer's prepare read.
    /// </summary>
    private Command BuildGalaxyNucleiCommand()
    {
        var bakeOpt = new Option<string>("--bake") { Description = "The bake whose retained masters and P0 cells are read.", Required = true };
        var platesOpt = new Option<string>("--plates")
        {
            Description = "The starless-plates store (tianwen dataset starless-plates) whose field profiles give each master's star FWHM.",
            Required = true,
        };
        var outOpt = new Option<string>("--out", "-o") { Description = "The nuclei list to write (session TAB name TAB x TAB y TAB peak sigma TAB extended share). Omit to count only." };
        var cellsOutOpt = new Option<string>("--cells-out") { Description = "The cell list of the bake's cells holding a listed nucleus (x TAB y TAB session id)." };
        var ellipsesOutOpt = new Option<string>("--ellipses-out")
        {
            Description = "R14: the extent of every catalogued galaxy that reaches each solved master, nucleus or not, centred on it or " +
                          "up to 1,000 px off it (session TAB name TAB x TAB y TAB semi-major px TAB semi-minor px TAB angle deg TAB shaped), " +
                          "the catalogue's 25 B-mag isophote carried through the master's WCS: what a trainer's teacher mask " +
                          "(tianwen dataset teacher-mask) reads.",
        };
        var sessionFilterOpt = SessionSubstringOption("Case-insensitive substring of the session id (repeatable). None reads every session of the bake.");
        var minSigmaOpt = new Option<double>("--min-sigma")
        {
            Description = "A nucleus stands at least this many pixel sigma over its 30 to 50 px annulus.",
            DefaultValueFactory = _ => GalaxyNuclei.DefaultMinPeakSigma,
        };
        var marginOpt = new Option<int>("--margin")
        {
            Description = "A listed cell holds its nucleus at least this many pixels inside its edge.",
            DefaultValueFactory = _ => GalaxyNuclei.DefaultCellMarginPx,
        };
        var command = new Command("galaxy-nuclei",
            "List the catalogued galaxies' nuclei on a bake's plate-solved masters, and the cells holding them, for a training " +
            "export that keeps them in its truth (#1658).")
        {
            Options = { bakeOpt, platesOpt, outOpt, cellsOutOpt, ellipsesOutOpt, sessionFilterOpt, minSigmaOpt, marginOpt },
        };
        command.SetAction(async (parseResult, ct) =>
        {
            if (objectDb is null)
            {
                consoleHost.WriteError("galaxy-nuclei needs the object catalogue, which this host did not provide");
                return 1;
            }
            await objectDb.InitDBAsync(waitForTycho2BulkLoad: false, ct);
            var bake = parseResult.Required(bakeOpt);
            var plates = parseResult.Required(platesOpt);
            var filters = parseResult.GetValue(sessionFilterOpt) ?? [];
            var minSigma = parseResult.GetValue(minSigmaOpt);
            var margin = parseResult.GetValue(marginOpt);
            var listing = await DatasetDegradationExporter.ListGalaxyNucleiAsync(bake, plates, objectDb, [.. filters], minSigma, margin, logger, ct, Say);
            foreach (var row in listing.Nuclei)
            {
                consoleHost.WriteScrollable(string.Create(CultureInfo.InvariantCulture,
                    $"[galaxy-nuclei] {row.Nucleus.Name,-10} {row.Nucleus.PeakSigma,7:F0} sigma, {row.Nucleus.ExtendedShare:F2} at the FWHM ring, x{row.Nucleus.X} y{row.Nucleus.Y}, {row.Cells.Length} cells  {row.SessionId}"));
            }
            foreach (var unsolved in listing.Unsolved)
            {
                consoleHost.WriteScrollable($"[galaxy-nuclei] no plate solution, not read: {unsolved}");
            }
            consoleHost.WriteScrollable(
                $"[galaxy-nuclei] {listing.Nuclei.Length} nuclei in {listing.Nuclei.Select(static r => r.SessionId).Distinct().Count()} of {listing.Sessions} sessions " +
                $"({listing.Unsolved.Length} without a plate solution), {listing.Nuclei.Sum(static r => r.Cells.Length)} cells holding one");
            string[] header =
            [
                $"tianwen dataset galaxy-nuclei --bake {bake} --plates {plates} --min-sigma {minSigma.ToString(CultureInfo.InvariantCulture)} --margin {margin}",
                $"rule: a catalogued galaxy within {GalaxyNuclei.SearchPx} px of a peak {minSigma.ToString(CultureInfo.InvariantCulture)} pixel sigma or more over its " +
                $"{GalaxyNuclei.AnnulusInnerPx} to {GalaxyNuclei.AnnulusOuterPx} px annulus, holding {GalaxyNuclei.MinExtendedShare.ToString(CultureInfo.InvariantCulture)} of it at the field FWHM rounded up",
                .. filters.Select(static f => $"session filter: {f}"),
            ];
            if (parseResult.GetValue(outOpt) is { } outPath)
            {
                GalaxyNucleusList.Write(outPath, header, listing.Nuclei.Select(static r => (r.SessionId, r.Nucleus)));
                consoleHost.WriteScrollable($"[galaxy-nuclei] list: {outPath}");
            }
            if (parseResult.GetValue(cellsOutOpt) is { } cellsPath)
            {
                var cells = listing.Nuclei
                    .SelectMany(static r => r.Cells.Select(c => (r.SessionId, c.X, c.Y)))
                    .Distinct()
                    .OrderBy(static c => c.SessionId, StringComparer.Ordinal).ThenBy(static c => c.Y).ThenBy(static c => c.X);
                DatasetCellList.Write(cellsPath, header, cells);
                consoleHost.WriteScrollable($"[galaxy-nuclei] cells: {cellsPath}");
            }
            if (parseResult.GetValue(ellipsesOutOpt) is { } ellipsesPath)
            {
                GalaxyEllipseList.Write(ellipsesPath, [.. header, "extents: the catalogue's major and minor axes and position angle through each master's WCS"], listing.Ellipses);
                consoleHost.WriteScrollable($"[galaxy-nuclei] {listing.Ellipses.Length} galaxy extents ({listing.Ellipses.Count(static e => !e.Ellipse.Shaped)} " +
                                            $"without a catalogued size, {GalaxyNuclei.UnshapedSemiAxisPx} px round): {ellipsesPath}");
            }
            return 0;
        });
        return command;
    }

    /// <summary>
    /// <c>tianwen dataset noise-check</c>: E16b's check D2, the injection's noise model against the half pairs per
    /// channel on the cells an export would write (<see cref="DatasetDegradationExporter.CheckInjectionAsync"/>), under
    /// the half-pair anchor and the sub-MAD one. Exits 1 when the half-pair anchor misses its tolerance.
    /// </summary>
    private Command BuildNoiseCheckCommand()
    {
        var bakeOpt = new Option<string>("--bake") { Description = "The bake.", Required = true };
        var sessionFilterOpt = SessionSubstringOption("Case-insensitive substring of the session id (repeatable), as the export takes them.");
        var cellsOpt = new Option<int>("--cells") { Description = "The export's --cells.", DefaultValueFactory = _ => 120 };
        var seedOpt = new Option<int>("--seed") { Description = "The export's --seed.", DefaultValueFactory = _ => 1 };
        var extraCellsOpt = new Option<string>("--extra-cells") { Description = "The export's --extra-cells list." };
        var quietTolOpt = new Option<double>("--quiet-tolerance") { Description = "Largest miss of the half-pair anchor on quiet cells.", DefaultValueFactory = _ => 0.10 };
        var brightTolOpt = new Option<double>("--bright-tolerance") { Description = "Largest miss of the gated anchor on bright cells.", DefaultValueFactory = _ => 0.15 };
        var anchorOpt = new Option<string>("--anchor")
        {
            Description = "The anchor the tolerances gate: master-calibration (the one E16b injects with), sub-calibrations, " +
                          "sub-mad, half-pairs, blocks (the shipped estimator re-run on the whole master, E16c's parity " +
                          "control) or stderr (the master's measured standard error sidecar, E16c step 2; NaN where a master " +
                          "has none). All are printed, with E16c's fine-scale candidate at a ratio of 1 (fine-raw).",
            DefaultValueFactory = _ => "master-calibration",
        };
        var tableOpt = new Option<string>("--table")
        {
            Description = "Write a per-session table (tab-separated): the integration, each anchor's quiet-cell median per " +
                          "channel, the fine-scale candidate's raw reading and the finest scale's ratio of the session's own " +
                          "half-pair noise (E16c).",
        };
        var cellTableOpt = new Option<string>("--cell-table")
        {
            Description = "Write every checked cell (tab-separated): session, cell, quiet or bright, the integration, and each " +
                          "anchor's measured over predicted per channel, so a reading can be set against what the cell holds.",
        };
        var brightGateOpt = new Option<string>("--bright-gate")
        {
            Description = "How bright cells are gated: absolute (their pooled ratio within --bright-tolerance of 1, D2 as " +
                          "registered) or relative (in every session with both, the bright cells' ratio within --bright-tolerance " +
                          "of its quiet cells', which tests the noise model's LEVEL dependence apart from a session's anchor; " +
                          "E16b's third amendment).",
            DefaultValueFactory = _ => "absolute",
        };
        var command = new Command("noise-check",
            "Check the injected noise's model against the half pairs, per channel, on quiet and bright cells (E16b's D2).")
        {
            Options = { bakeOpt, sessionFilterOpt, cellsOpt, seedOpt, extraCellsOpt, quietTolOpt, brightTolOpt, anchorOpt, brightGateOpt, tableOpt, cellTableOpt },
        };
        command.SetAction(async (parseResult, ct) =>
        {
            var rows = await DatasetDegradationExporter.CheckInjectionAsync(
                parseResult.Required(bakeOpt), [.. parseResult.GetValue(sessionFilterOpt) ?? []],
                parseResult.GetValue(cellsOpt), parseResult.GetValue(seedOpt), parseResult.GetValue(extraCellsOpt), logger, ct, Say);
            if (rows.Length == 0)
            {
                consoleHost.WriteError("[noise-check] no cell could be read");
                return 1;
            }
            var quietTol = parseResult.GetValue(quietTolOpt);
            var brightTol = parseResult.GetValue(brightTolOpt);
            var anchorName = parseResult.GetValue(anchorOpt) ?? "master-calibration";
            Func<DatasetDegradationExporter.InjectionCheckRow, double[]>? gated = anchorName switch
            {
                "master-calibration" => static r => r.MasterCalibration,
                "sub-calibrations" => static r => r.SubCalibrations,
                "sub-mad" => static r => r.SubMad,
                "half-pairs" => static r => r.HalfPairs,
                "blocks" => static r => r.EstimatedBlocks,
                "stderr" => static r => r.StandardError,
                _ => null,
            };
            if (gated is null)
            {
                consoleHost.WriteError($"--anchor must be master-calibration, sub-calibrations, sub-mad, half-pairs, blocks or stderr, got '{anchorName}'");
                return 1;
            }
            var brightGate = parseResult.GetValue(brightGateOpt) ?? "absolute";
            if (brightGate is not ("absolute" or "relative"))
            {
                consoleHost.WriteError($"--bright-gate must be absolute or relative, got '{brightGate}'");
                return 1;
            }
            var relativeBright = brightGate == "relative";
            // The widest session's channel count; a mono session counts in channel 0 alone, so pooling never indexes a
            // channel a row does not have (a run can hold mono and colour sessions together).
            var channels = rows.Max(static r => r.HalfPairs.Length);
            var pass = true;
            foreach (var bright in new[] { false, true })
            {
                var group = rows.Where(r => r.Bright == bright).ToList();
                if (group.Count == 0)
                {
                    consoleHost.WriteScrollable($"[noise-check] {(bright ? "bright" : "quiet")}: no cells");
                    pass &= !bright;
                    continue;
                }
                var tol = bright ? brightTol : quietTol;
                var pairs = Pool(group, static r => r.HalfPairs, channels);
                var subMad = Pool(group, static r => r.SubMad, channels);
                var subCal = Pool(group, static r => r.SubCalibrations, channels);
                var masterCal = Pool(group, static r => r.MasterCalibration, channels);
                var blocks = Pool(group, static r => r.EstimatedBlocks, channels);
                var fineRaw = Pool(group, static r => r.FineScaleRaw, channels);
                var measured = Pool(group, static r => r.StandardError, channels);
                var gatedValues = Pool(group, gated, channels).Where(double.IsFinite).ToArray();
                // Relative: each session's bright cells against its OWN quiet cells, so the level model is tested apart
                // from how well the anchor reads that session's sky; the worst session and channel decide.
                var relative = bright && relativeBright ? BrightOverQuiet(rows, gated, channels).ToList() : null;
                var ok = relative is null
                    ? gatedValues.Length > 0 && gatedValues.All(v => Math.Abs(v - 1.0) <= tol)
                    : relative.Count > 0 && relative.All(s => s.Ratios.All(v => Math.Abs(v - 1.0) <= tol));
                pass &= ok;
                var gateText = relative is null
                    ? $"{anchorName} {(ok ? "within" : "OUTSIDE")} {tol:P0}"
                    : $"{anchorName} bright over quiet in {relative.Count} sessions, worst " +
                      $"{(relative.Count > 0 ? relative.SelectMany(static s => s.Ratios).MaxBy(static v => Math.Abs(v - 1.0)).ToString("F3", CultureInfo.InvariantCulture) : "-")}, " +
                      $"{(ok ? "within" : "OUTSIDE")} {tol:P0}";
                consoleHost.WriteScrollable(
                    $"[noise-check] {(bright ? "bright" : "quiet"),-6} {group.Count,5} cells over {group.Select(r => r.SessionId).Distinct().Count()} sessions, " +
                    $"measured / predicted per channel: master-calibration {Join(masterCal)}, sub-calibrations {Join(subCal)}, " +
                    $"half-pairs {Join(pairs)}, sub-mad {Join(subMad)}, blocks {Join(blocks)}, fine-raw {Join(fineRaw)}, stderr {Join(measured)}; {gateText}");
            }
            if (parseResult.GetValue(cellTableOpt) is { } cellTablePath)
            {
                await File.WriteAllLinesAsync(cellTablePath, NoiseCheckCellTable(rows), ct);
                consoleHost.WriteScrollable($"[noise-check] per-cell table -> {cellTablePath}");
            }
            if (parseResult.GetValue(tableOpt) is { } tablePath)
            {
                await File.WriteAllLinesAsync(tablePath, NoiseCheckTable(rows), ct);
                consoleHost.WriteScrollable($"[noise-check] per-session table -> {tablePath}");
            }
            foreach (var session in rows.GroupBy(static r => r.SessionId).OrderBy(static g => g.Key, StringComparer.Ordinal))
            {
                // A session's own channel count: a run can hold mono and colour sessions together.
                var own = session.First().HalfPairs.Length;
                var q = session.Where(static r => !r.Bright).ToList();
                var b = session.Where(static r => r.Bright).ToList();
                consoleHost.WriteScrollable(
                    $"[noise-check]   {session.Key}: {anchorName} quiet {q.Count} " +
                    $"{(q.Count > 0 ? string.Join("/", Enumerable.Range(0, own).Select(c => Median(q.Select(r => gated(r)[c])).ToString("F2", CultureInfo.InvariantCulture))) : "-")}, " +
                    $"bright {b.Count} {(b.Count > 0 ? string.Join("/", Enumerable.Range(0, own).Select(c => Median(b.Select(r => gated(r)[c])).ToString("F2", CultureInfo.InvariantCulture))) : "-")}");
            }
            consoleHost.WriteScrollable($"[noise-check] {(pass ? "PASS" : "FAIL")}");
            return pass ? 0 : 1;

            static string Join(double[] values) => string.Join(" / ", values.Select(v => v.ToString("F3", CultureInfo.InvariantCulture)));

            // E16c's per-session table: the integration, then every reading's quiet-cell median per channel (NaN past a
            // session's own channels, or with no quiet cell). fineScaleRaw is the candidate at a ratio of 1, so a ratio k
            // reads fineScaleRaw times k; pairFineScaleRatio is the k of the session's own half-pair noise.
            static IEnumerable<string> NoiseCheckTable(IReadOnlyList<DatasetDegradationExporter.InjectionCheckRow> all)
            {
                (string Name, Func<DatasetDegradationExporter.InjectionCheckRow, double[]> Of)[] readings =
                [
                    ("halfPairs", static r => r.HalfPairs), ("masterCalibration", static r => r.MasterCalibration),
                    ("subCalibrations", static r => r.SubCalibrations), ("subMad", static r => r.SubMad),
                    ("blocks", static r => r.EstimatedBlocks), ("fineScaleRaw", static r => r.FineScaleRaw),
                    ("pairFineScaleRatio", static r => r.PairFineScaleRatio), ("standardError", static r => r.StandardError),
                ];
                var width = all.Max(static r => r.HalfPairs.Length);
                var header = new List<string> { "session", "integration", "channels", "quietCells", "brightCells" };
                foreach (var (name, _) in readings)
                {
                    header.AddRange(Enumerable.Range(0, width).Select(c => $"{name}{c}"));
                }
                yield return string.Join('\t', header);
                foreach (var session in all.GroupBy(static r => r.SessionId).OrderBy(static g => g.Key, StringComparer.Ordinal))
                {
                    var first = session.First();
                    var own = first.HalfPairs.Length;
                    var q = session.Where(static r => !r.Bright).ToList();
                    var cells = new List<string> { session.Key, first.Integration, own.ToString(CultureInfo.InvariantCulture),
                        q.Count.ToString(CultureInfo.InvariantCulture), session.Count(static r => r.Bright).ToString(CultureInfo.InvariantCulture) };
                    foreach (var (_, of) in readings)
                    {
                        cells.AddRange(Enumerable.Range(0, width).Select(c =>
                            (c < own && q.Count > 0 ? Median(q.Select(r => of(r)[c])) : double.NaN).ToString("F4", CultureInfo.InvariantCulture)));
                    }
                    yield return string.Join('\t', cells);
                }
            }

            static IEnumerable<string> NoiseCheckCellTable(IReadOnlyList<DatasetDegradationExporter.InjectionCheckRow> all)
            {
                (string Name, Func<DatasetDegradationExporter.InjectionCheckRow, double[]> Of)[] readings =
                [
                    ("halfPairs", static r => r.HalfPairs), ("masterCalibration", static r => r.MasterCalibration),
                    ("blocks", static r => r.EstimatedBlocks), ("standardError", static r => r.StandardError),
                ];
                var width = all.Max(static r => r.HalfPairs.Length);
                var header = new List<string> { "session", "x", "y", "bright", "integration", "channels" };
                foreach (var (name, _) in readings)
                {
                    header.AddRange(Enumerable.Range(0, width).Select(c => $"{name}{c}"));
                }
                yield return string.Join('\t', header);
                foreach (var r in all)
                {
                    var own = r.HalfPairs.Length;
                    var cells = new List<string> { r.SessionId, r.X.ToString(CultureInfo.InvariantCulture), r.Y.ToString(CultureInfo.InvariantCulture),
                        r.Bright ? "1" : "0", r.Integration, own.ToString(CultureInfo.InvariantCulture) };
                    foreach (var (_, of) in readings)
                    {
                        var values = of(r);
                        cells.AddRange(Enumerable.Range(0, width).Select(c =>
                            (c < own && c < values.Length ? values[c] : double.NaN).ToString("F4", CultureInfo.InvariantCulture)));
                    }
                    yield return string.Join('\t', cells);
                }
            }

            static IEnumerable<(string Session, double[] Ratios)> BrightOverQuiet(
                IEnumerable<DatasetDegradationExporter.InjectionCheckRow> all,
                Func<DatasetDegradationExporter.InjectionCheckRow, double[]> gate,
                int channels)
            {
                foreach (var session in all.GroupBy(static r => r.SessionId).OrderBy(static g => g.Key, StringComparer.Ordinal))
                {
                    var quiet = session.Where(static r => !r.Bright).ToList();
                    var brightCells = session.Where(static r => r.Bright).ToList();
                    var own = Math.Min(channels, session.First().HalfPairs.Length);
                    if (quiet.Count > 0 && brightCells.Count > 0)
                    {
                        yield return (session.Key, [.. Enumerable.Range(0, own)
                            .Select(c => Median(brightCells.Select(r => gate(r)[c])) / Median(quiet.Select(r => gate(r)[c])))]);
                    }
                }
            }

            // One channel's median over the rows that have it.
            static double[] Pool(
                IReadOnlyList<DatasetDegradationExporter.InjectionCheckRow> group,
                Func<DatasetDegradationExporter.InjectionCheckRow, double[]> of,
                int channels)
                => [.. Enumerable.Range(0, channels).Select(c => Median(group.Where(r => of(r).Length > c).Select(r => of(r)[c])))];

            static double Median(IEnumerable<double> values)
            {
                var sorted = values.Where(double.IsFinite).OrderBy(static v => v).ToArray();
                return sorted.Length == 0 ? double.NaN
                    : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2]
                    : 0.5 * (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]);
            }
        });
        return command;
    }

    /// <summary>
    /// <c>tianwen dataset noise-planes</c>: E16's per-pixel conditioning planes for a bake's real frames (master and
    /// half-masters), the calibration estimated from each session's retained master as a runner would, written
    /// under <c>--out</c> mirroring the tile paths for the trainer's <c>--prepare --sigma-root</c>.
    /// </summary>
    private Command BuildNoisePlanesCommand()
    {
        var bakeOpt = new Option<string>("--bake")
        {
            Description = "The bake: tiles-manifest.jsonl, tiles/ and session-masters/.",
            Required = true,
        };
        var outOpt = new Option<string>("--out", "-o")
        {
            Description = "Where the .sigma.f16 planes go, mirroring the bake's tile paths. Never the bake itself.",
            Required = true,
        };
        var sessionFilterOpt = SessionSubstringOption("Case-insensitive substring of the session id (repeatable); only matching sessions get planes.");
        var framesOpt = new Option<string>("--frames")
        {
            Description = "Comma-separated frames to write planes for. Default master,halfmaster_a,halfmaster_b.",
        };
        var command = new Command("noise-planes",
            "Write per-pixel noise planes beside a bake's master and half-master tiles, the noise estimated from the " +
            "retained linear master as inference estimates it (E16).")
        {
            Options = { bakeOpt, outOpt, sessionFilterOpt, framesOpt },
        };
        command.SetAction(async (parseResult, ct) =>
        {
            var bake = parseResult.Required(bakeOpt);
            var outRoot = parseResult.Required(outOpt);
            if (Path.GetFullPath(outRoot).TrimEnd(Path.DirectorySeparatorChar).Equals(
                    Path.GetFullPath(bake).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            {
                consoleHost.WriteError("--out must not be the bake: the planes are written apart from it");
                return 1;
            }
            var frames = (parseResult.GetValue(framesOpt) ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToImmutableArray();
            var results = await DatasetNoisePlaneExporter.RunAsync(
                new DatasetNoisePlaneExporter.Options(bake, outRoot, [.. parseResult.GetValue(sessionFilterOpt) ?? []], frames, Say),
                logger, ct);
            foreach (var r in results)
            {
                consoleHost.WriteScrollable(
                    $"[noise-planes] {r.SessionId}: {r.Tiles} planes; master sigma {DatasetNoisePlaneExporter.PerChannel(r.MasterSigma)} " +
                    $"at background {DatasetNoisePlaneExporter.PerChannel(r.Background)}; " +
                    $"sky plane master {r.SkyPlaneMaster:F3}, half {r.SkyPlaneHalf:F3}");
            }
            consoleHost.WriteScrollable($"[noise-planes] {results.Length} sessions, {results.Sum(r => r.Tiles)} planes under {outRoot}");
            return results.Length == 0 ? 2 : 0;
        });
        return command;
    }

    /// <summary>
    /// <c>tianwen dataset pair</c>: cross-night N2N pairs (denoiser H8). Two retained masters of one object
    /// on different nights, flattened, level matched, registered onto a midpoint grid so both carry the
    /// same resampling, stretched with one MTF, written as a P0-shaped cache whose half slots hold the
    /// two nights. The sidecar <c>pairs.jsonl</c> carries the per-pair statistics (FWHM both sides, the
    /// transform, gains, residual noise correlation) the plan wants in the run log before any training.
    /// </summary>
    private Command BuildPairCommand()
    {
        var bakeOpt = new Option<string>("--bake")
        {
            Description = "Dataset bake to read: it must hold tiles-manifest.jsonl and session-masters/.",
            Required = true,
        };
        var outOpt = new Option<string>("--out", "-o")
        {
            Description = "Where the pair cache is written. Must not be the bake itself.",
            Required = true,
        };
        var pairOpt = new Option<string[]>("--pair")
        {
            Description = $"An explicit pair as two session ids joined by '{DatasetCrossNightExporter.PairSeparator}', " +
                          "or three for a triple: the third night is written as measurement tiles the trainer never " +
                          "reads, and three nights are what separate a night's photon noise from its systematic. " +
                          "Repeatable. Without it, every two sessions of the bake sharing camera, object and filter on " +
                          "different nights are paired.",
            AllowMultipleArgumentsPerToken = false,
        };
        var objectOpt = new Option<string[]>("--object")
        {
            Description = "Discovery only: keep the groups whose object name contains this text (case-insensitive). Repeatable.",
        };
        var excludeOpt = new Option<string[]>("--exclude")
        {
            Description = "A session whose id contains this text stays out (mis-scaled darks, and anything else the plan flags). Repeatable.",
        };
        var fwhmOpt = new Option<double>("--max-fwhm-mismatch")
        {
            Description = "Relative FWHM difference between the two masters above which a pair is refused; 0.03 is what the pair table calls matched.",
            DefaultValueFactory = _ => 0.03,
        };
        var psfMatchOpt = new Option<bool>("--psf-match")
        {
            Description = "Beyond the mismatch, convolve the sharper night to the wider one (Gaussian, quadrature difference) instead of refusing.",
        };
        var cellsOpt = new Option<int>("--cells")
        {
            Description = "Tiles per pair, sampled with the P0 exporter's structure bias over the common footprint.",
            DefaultValueFactory = _ => 300,
        };
        var seedOpt = new Option<int>("--seed")
        {
            Description = "Folded into each pair's cell-sampling seed.",
            DefaultValueFactory = _ => 1,
        };
        var forceOpt = new Option<bool>("--force")
        {
            Description = "Re-export pairs the output manifest already lists.",
        };
        var quadStarsOpt = new Option<int>("--quad-stars")
        {
            Description = "Stars a side the quad matcher may use, or 0 to escalate 100 / 200 / 400. A partially " +
                          "overlapping pair is starved of common quads, not unregistrable.",
            DefaultValueFactory = _ => 0,
        };
        var psfToleranceOpt = new Option<double>("--psf-tolerance")
        {
            Description = "Relative FWHM difference the two EXPORTED sides must be inside; the match is iterated on " +
                          "the tiles, since the warp widens the two sides by different amounts.",
            DefaultValueFactory = _ => 0.01,
        };
        var psfIterationsOpt = new Option<int>("--psf-iterations")
        {
            Description = "Cap on those exported-side passes. 0 keeps the master-side behaviour.",
            DefaultValueFactory = _ => 4,
        };
        var injectOpt = new Option<int>("--inject-draws")
        {
            Description = "Degraded draws of night A written into the sub slots, or 0 for a plain pair export. With " +
                          "them the input distribution is the supervised arm's and only the TARGET differs.",
            DefaultValueFactory = _ => 0,
        };
        var minNoiseOpt = new Option<double>("--min-injected-noise")
        {
            Description = "Bottom of the injected level range, in multiples of the night's own measured noise.",
            DefaultValueFactory = _ => 0.5,
        };
        var maxNoiseOpt = new Option<double>("--max-injected-noise")
        {
            Description = "Top of that range.",
            DefaultValueFactory = _ => 3.0,
        };
        var warpSigmaOpt = new Option<double>("--warp-sigma")
        {
            Description = "Extra smoothing per injected realisation, in pixels: the shape calibration. Measure it per " +
                          "bake rather than inheriting it (0.5 is what the S-warped arms measured).",
            DefaultValueFactory = _ => 0.0,
        };

        var command = new Command("pair",
            "Export cross-night N2N pairs from a bake's retained linear masters: two nights of one object " +
            "flattened, level matched, registered onto one midpoint grid and stretched with one MTF, as a P0-shaped " +
            "cache whose half slots are the two nights.")
        {
            Options =
            {
                bakeOpt, outOpt, pairOpt, objectOpt, excludeOpt, fwhmOpt, psfMatchOpt, cellsOpt, seedOpt, forceOpt,
                quadStarsOpt, psfToleranceOpt, psfIterationsOpt, injectOpt, minNoiseOpt, maxNoiseOpt, warpSigmaOpt,
            },
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var pairs = ImmutableArray.CreateBuilder<DatasetCrossNightExporter.PairSpec>();
            foreach (var text in parseResult.GetValue(pairOpt) ?? [])
            {
                var parts = text.Split(DatasetCrossNightExporter.PairSeparator, StringSplitOptions.TrimEntries);
                if (parts.Length is < 2 or > 3 || Array.Exists(parts, string.IsNullOrEmpty))
                {
                    consoleHost.WriteError(
                        $"--pair must be two or three session ids joined by '{DatasetCrossNightExporter.PairSeparator}', got '{text}'");
                    return 1;
                }
                pairs.Add(new DatasetCrossNightExporter.PairSpec(parts[0], parts[1], parts.Length == 3 ? parts[2] : null));
            }

            var options = new DatasetCrossNightExporter.Options(
                BakeRoot: parseResult.Required(bakeOpt),
                OutDir: parseResult.Required(outOpt),
                Pairs: pairs.ToImmutable(),
                ObjectFilters: [.. parseResult.GetValue(objectOpt) ?? []],
                Exclude: [.. parseResult.GetValue(excludeOpt) ?? []],
                MaxFwhmMismatch: parseResult.GetValue(fwhmOpt),
                PsfMatch: parseResult.GetValue(psfMatchOpt),
                CellsPerPair: parseResult.GetValue(cellsOpt),
                Seed: parseResult.GetValue(seedOpt),
                Force: parseResult.GetValue(forceOpt),
                QuadStars: parseResult.GetValue(quadStarsOpt),
                PsfTolerance: parseResult.GetValue(psfToleranceOpt),
                PsfIterations: parseResult.GetValue(psfIterationsOpt),
                InjectDraws: parseResult.GetValue(injectOpt),
                MinInjectedNoise: parseResult.GetValue(minNoiseOpt),
                MaxInjectedNoise: parseResult.GetValue(maxNoiseOpt),
                WarpResampleSigma: parseResult.GetValue(warpSigmaOpt));

            var result = await DatasetCrossNightExporter.RunAsync(options, logger, ct);
            foreach (var p in result.Pairs)
            {
                consoleHost.WriteScrollable(
                    $"[pair] {p.PairId}: {p.Cells} cells, FWHM {p.FwhmA:F2}/{p.FwhmB:F2} -> {p.FwhmAfterA:F2}/{p.FwhmAfterB:F2} px" +
                    (p.BlurredSide.Length > 0 ? $" (night {p.BlurredSide} convolved by {p.BlurFwhmPx:F2} px)" : "") +
                    $", rotation {p.RotationDeg:F3} deg, scale {p.Scale:F5}, rms {p.RegistrationRmsPx:F2} px, overlap {p.OverlapFraction:P1}, " +
                    $"gain {string.Join('/', p.Gain.Select(g => g.ToString("G4")))}, " +
                    $"residual correlation {string.Join('/', p.ResidualCorrelation.Select(r => r.ToString("F3")))}" +
                    $", {p.RegistrationBasis}, {p.PsfPasses} psf pass(es)" +
                    (p.InjectedDraws > 0 ? $", {p.InjectedDraws} injected draws" : "") +
                    (p.SessionC.Length > 0 ? $", third night at {p.FwhmAfterC:F2} px" : ""));
            }
            foreach (var s in result.Skipped)
            {
                consoleHost.WriteScrollable($"[pair] skipped {s}");
            }
            consoleHost.WriteScrollable(
                $"[pair] {result.Pairs.Length} pairs exported, {result.Skipped.Length} skipped, {result.Failed} failed; " +
                $"manifest {result.TileManifestPath}, pair statistics {result.PairManifestPath}");
            return result.Failed > 0 && result.Pairs.Length == 0 ? 2 : 0;
        });

        return command;
    }

    /// <summary>
    /// <c>tianwen dataset tag-filter</c> writes a FILTER card into frames whose capture software
    /// never recorded one (a hand-fitted filter: N.I.N.A. only models a motorised wheel).
    ///
    /// <para>The alternative is <c>.tianwen-meta.json</c>, which declares the same thing and writes
    /// nothing. This exists for when you want the fact in the frames themselves, where every other
    /// tool can see it. It edits the primary header surgically and copies every other byte verbatim
    /// (see <see cref="FitsHeaderEditor"/>), and it is a DRY RUN unless <c>--apply</c> is passed.</para>
    ///
    /// <para>A de-duplicated archive files some nights twice, as hard links to one frame, and those
    /// are refused by default. <c>--hard-links relink</c> brings the other names along; because a
    /// shared frame has no per-name header, that necessarily changes files outside <c>--path</c>, so
    /// the summary lists them and the dry run lists them first.</para>
    /// </summary>
    private Command BuildTagFilterCommand()
        => BuildTagCardCommand(
            label: "tag-filter",
            keyword: "FILTER",
            cardComment: "Filter name",
            valueOptionName: "--filter",
            valueDescription: "Filter name to write, exactly as the capture software would have (e.g. \"Optolong L-Ultimate 3nm\").",
            summary: "Write a FILTER card into frames that never recorded one (header-surgical; dry run by default).",
            defaultFrameTypes: ["Light", "Flat", "DarkFlat"],
            frameTypeDescription: "IMAGETYP values to tag. Defaults to Light+Flat+DarkFlat, the types a filter is " +
                                  "meaningful for, so bad-pixel maps and master darks sitting in the same folder are left alone.",
            refusalAdvice: "Pass --hard-links relink to bring the other names along (they name the same frame, so the " +
                           "same filter applies to all of them), or declare the filter with a .tianwen-meta.json " +
                           "sidecar instead, which writes nothing and breaks no links.",
            readCurrent: meta => meta.Filter.IdentityKey);

    /// <summary>
    /// <c>tianwen dataset tag-object</c> corrects the <c>OBJECT</c> card, which is the target's name as
    /// it was typed into the sequence and therefore the one piece of capture metadata with a spelling
    /// mistake in it.
    ///
    /// <para>It is not cosmetic. <c>LightGroupKey</c> partitions a folder of lights by <c>OBJECT</c>, so
    /// the card decides what groups with what and names the master that comes out; and for a comet the
    /// card is the only place the frame says which body it is, which <c>CometDesignation.TryParse</c>
    /// then has to read back. A typo is a target the catalog cannot resolve and a master filed under a
    /// misspelling forever.</para>
    ///
    /// <para>Unlike <c>tag-filter</c>, this one <b>relabels</b> rather than fills in a blank, so the
    /// safety is the other way round: <c>--overwrite-existing</c> is implied, and <c>--expect</c> is
    /// the guard, refusing any frame whose <c>OBJECT</c> is not exactly the string being corrected.
    /// Without it, pointing this at a folder that happens to hold two targets renames both.</para>
    /// </summary>
    private Command BuildTagObjectCommand()
        => BuildTagCardCommand(
            label: "tag-object",
            keyword: "OBJECT",
            cardComment: "Name of the object of interest",
            valueOptionName: "--object",
            valueDescription: "Object name to write. For a comet prefer a form its own catalog can read back, " +
                              "e.g. \"10P/Tempel 2\" -- CometDesignation.TryParse takes the designation off the front.",
            summary: "Correct the OBJECT card on frames whose target was mistyped at capture (header-surgical; dry run by default).",
            defaultFrameTypes: ["Light"],
            frameTypeDescription: "IMAGETYP values to relabel. Defaults to Light alone: a flat or a dark carries " +
                                  "whatever the capture software parked in OBJECT (\"FlatWizard\", \"Target\") and " +
                                  "naming a sky target on one would be a lie about what it is.",
            refusalAdvice: "Pass --hard-links relink to bring the other names along (they name the same frame, so the " +
                           "same target applies to all of them).",
            readCurrent: meta => meta.ObjectName,
            relabels: true);

    /// <summary>
    /// Corrects <c>SITEELEV</c>, the observing site's elevation in metres.
    ///
    /// <para>Unlike the other two this one applies to EVERY frame type, because the site is a
    /// property of where the rig stood and a dark was taken in the same place as a light. A comet
    /// stack is the consumer that cares: a topocentric ephemeris is asked from the site the frames
    /// record. Be clear about the stakes though -- an elevation wrong by 46 m moves a derived comet
    /// rate by 0.00002 px over a night, so this corrects the RECORD rather than fixing a measurement.
    /// Latitude and longitude are the site values that actually matter.</para>
    /// </summary>
    private Command BuildTagSiteElevationCommand()
        => BuildTagCardCommand(
            label: "tag-site-elevation",
            keyword: "SITEELEV",
            cardComment: "[m] Observation site elevation",
            valueOptionName: "--elevation",
            valueDescription: "Site elevation in METRES above mean sea level, e.g. 74. Written as a numeric card, "
                              + "right-justified and unquoted, so readers that type their cards get a number.",
            summary: "Correct the SITEELEV card on frames whose capture profile recorded the wrong site elevation "
                     + "(header-surgical; dry run by default).",
            defaultFrameTypes: ["Light", "Dark", "Flat", "Bias", "DarkFlat"],
            frameTypeDescription: "IMAGETYP values to amend. Defaults to every frame type, unlike tag-filter and "
                                  + "tag-object: where the rig STOOD is true of a dark, a bias and a dark-flat just as "
                                  + "much as of a light. DarkFlat is in the list deliberately -- it is a real captured "
                                  + "frame type in the standard CMOS flat workflow, and leaving it out made this claim "
                                  + "of \"every frame type\" quietly false.",
            refusalAdvice: "Pass --hard-links relink to bring the other names along (they name the same frame, so the "
                           + "same site applies to all of them).",
            readCurrent: meta => float.IsNaN(meta.SiteElevation)
                ? null
                : meta.SiteElevation.ToString(CultureInfo.InvariantCulture),
            relabels: true,
            numeric: true);

    /// <summary>
    /// <c>tianwen dataset tag-saturation</c> corrects the <c>SATURATE</c> card on frames whose driver
    /// declared the converter's native full scale for a body that hands over LEFT-ALIGNED pixels.
    ///
    /// <para>A bit depth says how many LEVELS a converter produces, not where they sit in a 16-bit
    /// word, and the vendors disagree: a Player One IMX585 frame is every-value-a-multiple-of-16 and
    /// saturates at 65520, while a ZWO IMX533 frame carries its native 14-bit values unshifted. A
    /// driver deriving saturation from the depth is therefore right for one vendor and 16x low for the
    /// other, and 16x low is the damaging direction: everything above the declared value reads as
    /// saturated. On the 2023 Uranus-C lights measured here that would be 100 percent of the frame.</para>
    ///
    /// <para><b>The pixels are correct and are never touched.</b> Only the claim about them is wrong,
    /// which is why this is a header edit rather than a re-scale: re-scaling would make a frame
    /// incomparable with the same camera's older captures, and those are the frames it has to
    /// calibrate.</para>
    ///
    /// <para>Pair it with <c>--expect</c>, which is what keeps this surgical: quoting the wrong value
    /// you are replacing means a frame that already says something else is skipped rather than
    /// overwritten, so the command cannot be run twice to a different effect.</para>
    /// </summary>
    private Command BuildTagCardGenericCommand()
    {
        var keywordOpt = new Option<string>("--keyword")
        {
            Description = "FITS keyword to write, at most 8 characters, e.g. SATURATE. Case is preserved.",
            Required = true,
        };
        var commentOpt = new Option<string>("--comment")
        {
            Description = "Card comment, e.g. \"[adu] Saturation level\". Omit for none.",
            DefaultValueFactory = _ => "",
        };
        var numericOpt = new Option<bool>("--numeric")
        {
            Description = "Write the value as a NUMBER (right-justified, unquoted) rather than a quoted string, "
                          + "and compare --expect as a number. Spelling differs between capture software (74, "
                          + "74.0, 7.4E1 are one elevation), so a text compare would refuse every frame while "
                          + "reporting a value that looks identical to the one asked for.",
        };
        return BuildTagCardCommand(
            label: "tag-card",
            keyword: null,
            cardComment: null,
            valueOptionName: "--value",
            valueDescription: "Value to write into --keyword.",
            summary: "Write or correct ONE arbitrary FITS card across a folder of frames (header-surgical; dry "
                     + "run by default). The general form of tag-filter, tag-object and tag-site-elevation, for a "
                     + "card TianWen does not model: it guards on the RAW card rather than on parsed metadata.",
            defaultFrameTypes: ["Light", "Dark", "Flat", "Bias", "DarkFlat"],
            frameTypeDescription: "IMAGETYP values to amend. Defaults to every frame type, because an arbitrary "
                                  + "card carries no assumption about which kinds of frame it applies to; narrow it "
                                  + "when the card is only true of some.",
            refusalAdvice: "Pass --hard-links relink to bring the other names along, but think first: unlike a "
                           + "filter or a site, an arbitrary card is not necessarily true of every name a frame has.",
            readCurrent: null,
            relabels: true,
            numeric: false,
            extraOptions: [keywordOpt, commentOpt, numericOpt],
            resolveKeyword: parse => parse.GetValue(keywordOpt) ?? "",
            resolveComment: parse => parse.GetValue(commentOpt) ?? "",
            resolveNumeric: parse => parse.GetValue(numericOpt));
    }

    /// <summary>
    /// <c>tianwen dataset tag-frame-type</c> fills in the frame type on frames whose capture software
    /// never wrote it in full.
    ///
    /// <para>SharpCap 4 writes the frame type into <c>FRAMETYP</c> only, SharpCap 3 writes no type card at
    /// all, and N.I.N.A. writes only <c>IMAGETYP</c>. TianWen reads <c>FRAMETYP</c> first while
    /// <c>IMAGETYP</c> is the card every other tool keys on: a survey of the archive that read only it
    /// reported 28,803 untyped frames when 18,492 of them stated a type. The untyped family is invisible
    /// to the stacker and the dataset builder until something says what each frame is.</para>
    ///
    /// <para><b>The type is never inferred here.</b> It is measured beforehand, one capture run at a
    /// time (a solve answers for a light; the level against a bias at the same gain and offset for the
    /// rest, since a warm dark yields plenty of star-shaped hot pixels), and passed in. Both cards are
    /// written in one rewrite by <see cref="FitsHeaderEditor.SetFrameTypeAsync"/>, which leaves a card
    /// that already states the type untouched and refuses a frame stating a DIFFERENT one: changing a
    /// stated type is <c>relabel-frame-type</c>, a separately named act.</para>
    /// </summary>
    private Command BuildTagFrameTypeCommand()
        => BuildTagCardCommand(
            label: "tag-frame-type",
            keyword: "IMAGETYP",
            cardComment: "Type of exposure",
            valueOptionName: "--as",
            valueDescription: "Frame type to state, spelled the way TianWen's own writer spells it: " +
                              string.Join(", ", BackfillableFrameTypes) + ". Written to IMAGETYP and FRAMETYP " +
                              "wherever either is absent.",
            summary: "Fill in IMAGETYP/FRAMETYP on frames whose capture software never wrote them (header-surgical; dry run by default).",
            defaultFrameTypes: ["None"],
            frameTypeDescription: "Which frames to fill in, by the type they already state. Defaults to None: a frame with no " +
                                  "FRAMETYP, IMAGETYP or FRAME card, plus any frame already stating the --as type, whose " +
                                  "missing card is completed. A different stated type is refused here; correcting one is " +
                                  "relabel-frame-type.",
            refusalAdvice: "Pass --hard-links relink to bring the other names along (they name the same frame, so the " +
                           "same type applies to all of them).",
            readCurrent: meta => meta.FrameType.ToFITSValue(),
            overwriteDescription: "Ignored: a card already stating the type is kept as it is, and changing a stated type " +
                                  "is relabel-frame-type.",
            validateArguments: ValidateFillFrameTypeArguments,
            tagFile: TagFrameTypeAsync);

    /// <summary>
    /// <c>tianwen dataset relabel-frame-type</c> corrects a frame type the capture software got WRONG,
    /// in both cards at once.
    ///
    /// <para>SharpCap's type is a dropdown, and 2024-02-03 holds 70 darks and 304 flats it typed
    /// <c>Light</c>. Because the reader takes <c>FRAMETYP</c> first, filing them as they are would hand
    /// the bake two extra "light" sessions. This is the <c>tag-object</c> shape: a relabel, bounded by
    /// naming the ONE wrong type being corrected in <c>--frame-type</c>, so a folder that turns out to
    /// hold something else is refused frame by frame instead of relabelled wholesale. The evidence that
    /// the label is wrong comes from the pixels and the sky, measured beforehand, never from here.</para>
    /// </summary>
    private Command BuildRelabelFrameTypeCommand()
        => BuildTagCardCommand(
            label: "relabel-frame-type",
            keyword: "FRAMETYP",
            cardComment: "Type of exposure",
            valueOptionName: "--as",
            valueDescription: "The frame type the frames really are, spelled the way TianWen's own writer spells it: " +
                              string.Join(", ", BackfillableFrameTypes) + ".",
            summary: "Correct a frame type the capture software recorded wrongly, in IMAGETYP and FRAMETYP together " +
                     "(header-surgical; dry run by default).",
            defaultFrameTypes: [],
            frameTypeDescription: "REQUIRED: the one wrong type being corrected (e.g. --frame-type Light --as Dark). A frame " +
                                  "stating anything else, or already stating the --as type in both cards, is left alone.",
            refusalAdvice: "Pass --hard-links relink to bring the other names along (they name the same frame, so the " +
                           "same type applies to all of them).",
            readCurrent: meta => meta.FrameType.ToFITSValue(),
            overwriteDescription: "Ignored: correcting a type is by definition a replacement, bounded by --frame-type.",
            validateArguments: ValidateRelabelFrameTypeArguments,
            tagFile: TagFrameTypeAsync);

    private static Task<FitsHeaderEditor.TagResult> TagFrameTypeAsync(
        string file, string value, IReadOnlySet<FrameType> replaceable, FitsHeaderEditor.HardLinkPolicy hardLinks,
        bool apply, CancellationToken cancellationToken)
        => FitsHeaderEditor.SetFrameTypeAsync(
            file,
            FrameType.FromFITSValue(value) ?? throw new ArgumentException($"'{value}' is not a frame type", nameof(value)),
            replaceable, hardLinks, apply, cancellationToken);

    /// <summary>What a backfill may say a frame IS. <see cref="FrameType.Focus"/> is in because a
    /// focusing run is a captured frame that must never integrate as a light, and naming it is what keeps
    /// it out; <see cref="FrameType.Processed"/> and <see cref="FrameType.Scout"/> are not, since neither
    /// describes a raw capture that someone forgot to label.</summary>
    internal static readonly FrameType[] BackfillableFrameTypes =
        [FrameType.Light, FrameType.Dark, FrameType.Bias, FrameType.Flat, FrameType.DarkFlat, FrameType.Focus];

    /// <summary>--as must name a backfillable type in the writer's own spelling, or the error.</summary>
    private static string? ValidateFrameTypeValue(string value, out FrameType type)
    {
        if (FrameType.FromFITSValue(value) is not { } parsed || Array.IndexOf(BackfillableFrameTypes, parsed) < 0)
        {
            type = FrameType.None;
            return $"--as must be one of {string.Join(", ", BackfillableFrameTypes)}; got '{value}'";
        }
        type = parsed;
        // Refused rather than normalised: one archive carrying 'DARK' and 'Dark' side by side is exactly
        // the drift a backfill should not add.
        return string.Equals(value, parsed.ToFITSValue(), StringComparison.Ordinal)
            ? null
            : $"--as '{value}' reads as {parsed}; write '{parsed.ToFITSValue()}', the spelling TianWen's own writer uses";
    }

    /// <summary>The argument check for <c>tag-frame-type</c>, or null when the arguments are sound.</summary>
    internal static string? ValidateFillFrameTypeArguments(string value, IReadOnlySet<FrameType> allowed)
    {
        if (ValidateFrameTypeValue(value, out var type) is { } error)
        {
            return error;
        }
        foreach (var stated in allowed)
        {
            if (stated != FrameType.None && stated != type)
            {
                return $"--frame-type {stated} with --as {type} would CHANGE a stated type; that is relabel-frame-type";
            }
        }
        return null;
    }

    /// <summary>The argument check for <c>relabel-frame-type</c>, or null when the arguments are sound.</summary>
    internal static string? ValidateRelabelFrameTypeArguments(string value, IReadOnlySet<FrameType> allowed)
    {
        if (ValidateFrameTypeValue(value, out var type) is { } error)
        {
            return error;
        }
        if (allowed.Count != 1 || allowed.Contains(FrameType.None) || allowed.Contains(type))
        {
            return "--frame-type must name exactly ONE wrong type being corrected, not None and not the --as type " +
                   $"(e.g. --frame-type Light --as {type})";
        }
        return null;
    }

    /// <summary>Reads a FITS numeric card body (or a --expect value) in the invariant culture, which
    /// is the only correct reading: a header is ASCII and its numbers are never localised, so a
    /// machine set to a decimal-comma locale must not parse "74.0" as 740.</summary>
    /// <summary>`--site lat,lon` in decimal degrees, or null when not given; a malformed or out-of-range
    /// value is an argument error rather than a silently ignored site.</summary>
    internal static (double LatitudeDeg, double LongitudeDeg)? ParseSite(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 2
            || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)
            || Math.Abs(lat) > 90.0 || Math.Abs(lon) > 180.0)
        {
            throw new ArgumentException($"--site expects 'lat,lon' in decimal degrees (latitude within 90, longitude within 180), got '{text}'.");
        }

        return (lat, lon);
    }

    private static bool TryParseCard(string? text, out double value)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private Command BuildTagCardCommand(
        string label,
        // Null for the generic verb, whose keyword and comment are OPTIONS rather than a property of
        // the command, and so are known per invocation instead of at construction. Everything built
        // here that would name the card says "the card" instead; the resolvers below supply the real
        // values once the arguments are parsed.
        string? keyword,
        string? cardComment,
        string valueOptionName,
        string valueDescription,
        string summary,
        string[] defaultFrameTypes,
        string frameTypeDescription,
        string refusalAdvice,
        // Null for a verb naming an arbitrary keyword: ImageMeta models only the cards it knows, so a
        // generic card edit has to guard against the CARD instead. See the fallback at the use site.
        Func<ImageMeta, string?>? readCurrent,
        bool relabels = false,
        bool numeric = false,
        Func<string, IReadOnlySet<FrameType>, string?>? validateArguments = null,
        string? overwriteDescription = null,
        Func<string, string, IReadOnlySet<FrameType>, FitsHeaderEditor.HardLinkPolicy, bool, CancellationToken,
            Task<FitsHeaderEditor.TagResult>>? tagFile = null,
        Option[]? extraOptions = null,
        Func<ParseResult, string>? resolveKeyword = null,
        Func<ParseResult, string>? resolveComment = null,
        Func<ParseResult, bool>? resolveNumeric = null)
    {
        // What the card is CALLED in help text, before any arguments exist to say.
        var cardName = keyword ?? "the card";
        var pathOpt = new Option<string>("--path")
        {
            Description = "Directory holding the frames to tag (see --recursive).",
            Required = true,
        };
        var valueOpt = new Option<string>(valueOptionName)
        {
            Description = valueDescription,
            Required = true,
        };
        var expectOpt = new Option<string?>("--expect")
        {
            Description = $"Only touch a frame whose current {cardName} already reads this"
                          + (numeric
                              ? ", compared as a NUMBER so 74 matches a card reading 74.0. "
                              : ", compared exactly. ")
                          + "The guard against amending a folder that turns out to be less uniform than you "
                          + "thought; the dry run reports every frame it refused and what that frame actually says.",
        };
        var recursiveOpt = new Option<bool>("--recursive") { Description = "Descend into subdirectories.", DefaultValueFactory = _ => true };
        var applyOpt = new Option<bool>("--apply") { Description = "Actually write. Omit for a dry run that reports what would change." };
        var overwriteOpt = new Option<bool>("--overwrite-existing")
        {
            Description = overwriteDescription ?? (relabels
                ? $"Ignored: correcting {cardName} is by definition a replacement, so this is always on. Use --expect to bound it."
                : $"Also replace a {cardName} card that already has a value. Off by default: filling in what " +
                  "was never recorded is a different and far safer act than relabelling a frame that stated its own."),
        };
        var frameTypesOpt = new Option<string[]>("--frame-type")
        {
            Description = frameTypeDescription,
            AllowMultipleArgumentsPerToken = true,
            DefaultValueFactory = _ => defaultFrameTypes,
        };
        var hardLinksOpt = new Option<FitsHeaderEditor.HardLinkPolicy>("--hard-links")
        {
            Description = "What to do with a frame that other paths also point at (a de-duplicated archive files " +
                          "one night twice). refuse: skip it and report where the other names are (default). " +
                          "relink: amend one name, then re-point the others at the amended frame, so all the names " +
                          "keep sharing one physical file. diverge: amend this name only and leave the others on " +
                          "the old header.",
            DefaultValueFactory = _ => FitsHeaderEditor.HardLinkPolicy.Refuse,
        };

        var command = new Command(label, summary)
        {
            pathOpt, valueOpt, expectOpt, recursiveOpt, applyOpt, overwriteOpt, frameTypesOpt, hardLinksOpt,
        };
        foreach (var extra in extraOptions ?? [])
        {
            command.Options.Add(extra);
        }

        command.SetAction(async (parseResult, ct) =>
        {
            var path = parseResult.Required(pathOpt);
            if (!Directory.Exists(path))
            {
                consoleHost.WriteError($"Directory does not exist: {path}");
                return 1;
            }
            var cardValue = parseResult.Required(valueOpt);
            // A named verb knows all three at construction; the generic one learns them from its own
            // options here. Everything below reads these, never the captured parameters.
            var kw = resolveKeyword?.Invoke(parseResult) ?? keyword
                ?? throw new InvalidOperationException($"[{label}] has neither a keyword nor a resolver.");
            var cmt = resolveComment?.Invoke(parseResult) ?? cardComment ?? "";
            var isNumeric = resolveNumeric?.Invoke(parseResult) ?? numeric;
            if (kw.Length is 0 or > 8)
            {
                consoleHost.WriteError($"[{label}] --keyword: a FITS keyword is 1 to 8 characters, got '{kw}'");
                return 1;
            }
            // A numeric card is parsed ONCE, here, so a malformed number fails before a single file
            // is opened rather than 186 times inside the loop.
            var numericValue = 0.0;
            if (isNumeric && !TryParseCard(cardValue, out numericValue))
            {
                consoleHost.WriteError($"[{label}] {valueOptionName}: expected a number, got '{cardValue}'");
                return 1;
            }
            var expect = parseResult.GetValue(expectOpt);
            var apply = parseResult.GetValue(applyOpt);
            // A relabelling command replaces by definition: the card it corrects already has the wrong
            // value in it, so honouring the default here would skip every frame it exists to fix.
            var overwrite = relabels || parseResult.GetValue(overwriteOpt);
            var hardLinks = parseResult.GetValue(hardLinksOpt);

            var allowed = new HashSet<FrameType>();
            foreach (var name in parseResult.Required(frameTypesOpt))
            {
                if (FrameType.FromFITSValue(name) is { } ft)
                {
                    allowed.Add(ft);
                }
                else
                {
                    consoleHost.WriteError($"Unrecognised frame type: {name}");
                    return 1;
                }
            }
            // Before a single file is opened: an argument combination that would write something wrong
            // must fail as an argument error, not as a dry run that looks plausible.
            if (validateArguments?.Invoke(cardValue, allowed) is { } argumentError)
            {
                consoleHost.WriteError($"[{label}] {argumentError}");
                return 1;
            }

            var files = FileEnumeration.EnumerateFiles(path, FitsFolderFrameSource.FitsExtensions, parseResult.GetValue(recursiveOpt))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            consoleHost.WriteScrollable(
                $"[{label}] {(apply ? "APPLYING" : "DRY RUN")}: {kw}='{cardValue}'"
                + (expect is null ? "" : $" where {kw}='{expect}'")
                + $" over {files.Length} FITS file(s) under {path}");

            var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var failures = 0;
            var refused = 0;
            // Every other name a relink reaches, so the summary can say what was touched beyond the
            // files that were actually walked. A shared frame cannot be tagged under one name only,
            // so this list is the honest scope of the command and not a footnote.
            var reached = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    // The --expect guard is checked here rather than inside the editor because it is a
                    // question about the CALLER's intent ("I believe this folder is all one target"),
                    // not about whether the frame can be amended. Reading the header first costs one
                    // 2880-byte block against a file we are about to rewrite anyway.
                    if (expect is not null)
                    {
                        // A verb that names a MODELLED card reads it off ImageMeta, which is the same
                        // value the rest of TianWen acts on. A verb naming an arbitrary keyword has no
                        // such field, so it reads the raw card through the editor's own parse: the
                        // guard then compares against exactly what the writer is about to replace.
                        var current = readCurrent is not null
                            ? Image.TryReadFitsHeader(file, out var head) ? readCurrent(head.Meta) : null
                            : await FitsHeaderEditor.TryReadCardAsync(file, kw, ct);
                        // A numeric card is compared as a NUMBER, never as text: the same elevation is
                        // spelled 74, 74.0 and 7.4E1 by different capture software, and a string compare
                        // would refuse every frame while reporting a value that looks identical to the one
                        // asked for -- the most confusing possible failure.
                        var matches = isNumeric
                            ? TryParseCard(current, out var currentValue) && TryParseCard(expect, out var expectValue)
                                && Math.Abs(currentValue - expectValue) <= 1e-6 * Math.Max(1.0, Math.Abs(expectValue))
                            : string.Equals(current, expect, StringComparison.Ordinal);
                        if (!matches)
                        {
                            var reason = $"skipped (--expect: {kw} is {current ?? "unreadable"})";
                            counts[reason] = counts.GetValueOrDefault(reason) + 1;
                            continue;
                        }
                    }

                    var result = tagFile is not null
                        ? await tagFile(file, cardValue, allowed, hardLinks, apply, ct)
                        : isNumeric
                        ? await FitsHeaderEditor.SetNumericCardAsync(
                            file, kw, numericValue, cmt, allowed,
                            overwriteExisting: overwrite, hardLinks: hardLinks, apply: apply,
                            cancellationToken: ct)
                        : await FitsHeaderEditor.SetStringCardAsync(
                            file, kw, cardValue, cmt, allowed,
                            overwriteExisting: overwrite, hardLinks: hardLinks, apply: apply,
                            cancellationToken: ct);
                    var key = result.Outcome switch
                    {
                        FitsHeaderEditor.TagOutcome.Tagged => "tagged",
                        FitsHeaderEditor.TagOutcome.TaggedAndRelinked =>
                            $"tagged + {(apply ? "re-pointed" : "would re-point")} its other names",
                        FitsHeaderEditor.TagOutcome.AlreadyPresent => $"skipped (already has {result.ExistingValue})",
                        FitsHeaderEditor.TagOutcome.FrameTypeExcluded => $"skipped ({result.Detail})",
                        FitsHeaderEditor.TagOutcome.MultiplyLinked => "SKIPPED (hard-linked, see below)",
                        _ => $"UNREADABLE ({result.Detail})",
                    };
                    if (result.Outcome is FitsHeaderEditor.TagOutcome.MultiplyLinked)
                    {
                        refused++;
                    }
                    if (result.Outcome is FitsHeaderEditor.TagOutcome.TaggedAndRelinked)
                    {
                        foreach (var other in result.OtherLinks)
                        {
                            reached.Add(other);
                        }
                    }
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Report and continue: one locked or bad file must not abandon the rest, and the
                    // editor guarantees it left that original untouched.
                    failures++;
                    consoleHost.WriteError($"[{label}] FAILED {file}: {ex.Message}");
                }
            }

            foreach (var (key, count) in counts)
            {
                consoleHost.WriteScrollable($"[{label}]   {key}: {count}");
            }
            if (refused > 0)
            {
                consoleHost.WriteScrollable(
                    $"[{label}] {refused} file(s) are hard-linked, so another path holds the same frame and would " +
                    "keep the untagged header. That is how one night ends up filed twice and grouped as two " +
                    $"different sessions. {refusalAdvice}");
            }
            // Names already in the walked set are reported by their own outcome line, so what is left
            // is the honest answer to "what did this change that I did not point it at". Subtracting
            // them also makes a dry run and an --apply agree: without it the dry run counts a swept
            // sibling that the real run finds already tagged, and the two totals disagree for no
            // reason a reader could work out.
            reached.ExceptWith(files.Select(Path.GetFullPath));
            if (reached.Count > 0)
            {
                // Worth its own paragraph rather than a footnote: the command was given one directory
                // and this is what it touches beyond it. Unavoidable, since a shared frame has no
                // per-name header to differ in, but never something to discover afterwards.
                consoleHost.WriteScrollable(
                    $"[{label}] {reached.Count} further file(s) are OTHER NAMES for the same frames, outside the " +
                    $"{files.Length} walked, and are amended with them (a shared frame cannot carry two headers):");
                foreach (var other in reached.Take(20))
                {
                    consoleHost.WriteScrollable($"[{label}]     {other}");
                }
                if (reached.Count > 20)
                {
                    consoleHost.WriteScrollable($"[{label}]     ... and {reached.Count - 20} more");
                }
            }
            if (!apply)
            {
                consoleHost.WriteScrollable($"[{label}] nothing was written; re-run with --apply to commit.");
            }
            return failures > 0 ? 1 : 0;
        });

        return command;
    }
}
