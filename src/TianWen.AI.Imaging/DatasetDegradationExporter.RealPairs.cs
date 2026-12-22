using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.AI.Imaging.Onnx;
using TianWen.Lib;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Sources;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.AI.Imaging;

/// <summary>
/// Real pairs (docs/plans/star-remover-training.md, "Real pairs"): the Stars mode with nothing drawn. A cell's one draw is
/// the master's own cell, its real stars in, and its clean tile the starless plate's, so the plate builder's subtraction is
/// the truth. That truth holds only where the builder took a star out, so every draw carries its loss mask
/// (<see cref="RealPairMask"/>) and a trainer reads the export as a second cache with its masks.
/// </summary>
public static partial class DatasetDegradationExporter
{
    /// <summary>What a real pair's rows say where a drawn export names its placement and its profile.</summary>
    public const string RealPairsLabel = "Real";

    /// <summary><see cref="Options.SaturatedFraction"/>'s default, the one number for the option, the CLI and the check: a
    /// real-pairs export refuses any other value, which it would ignore.</summary>
    public const double DefaultSaturatedFraction = 0.25;

    /// <summary>
    /// Why <paramref name="options"/> cannot export real pairs, or null when it can or does not ask to
    /// (<see cref="Options.RealPairs"/>). A real pair has one draw and draws nothing, so an option that shapes a drawn star
    /// or a background, that names where a drawn star's profile comes from, or that sets the noise's level, shape or
    /// correlation has nothing to act on, and is refused by name before it is silently ignored. An option with a default
    /// that is no "off" (<see cref="Options.SaturatedFraction"/>) is refused when it differs from it. The warped shape's
    /// own parameters are read only under <see cref="NoiseShape.Warped"/>, which is itself refused.
    /// </summary>
    public static string? RealPairsRefusal(Options options)
    {
        if (!options.RealPairs)
        {
            return null;
        }
        if (options.Mode != DegradationMode.Stars)
        {
            return "real pairs are a Stars-mode export: the target is a starless plate";
        }
        if (options.Draws != 1)
        {
            return $"a real pair has one draw, the master's own cell; {options.Draws} draws were asked for";
        }
        (string Name, bool Given)[] drawn =
        [
            (nameof(Options.SyntheticBackground), options.SyntheticBackground),
            (nameof(Options.BrightKnotsWide), options.BrightKnotsWide),
            (nameof(Options.NebulaKnots), options.NebulaKnots),
            (nameof(Options.Steering), options.Steering is not null),
            (nameof(Options.NoiseScale), options.NoiseScale is not null),
            (nameof(Options.Placement), options.Placement != InjectionPlacement.Random),
            (nameof(Options.Profile), options.Profile != StarProfileFamily.Field),
            (nameof(Options.SaturatedFraction), options.SaturatedFraction != DefaultSaturatedFraction),
            (nameof(Options.PsfStorePath), options.PsfStorePath is not null),
            (nameof(Options.MeasureInjection), options.MeasureInjection),
            (nameof(Options.StarLobes), options.StarLobes),
            (nameof(Options.StarSubs), options.StarSubs),
            (nameof(Options.ChannelRelationSessions), options.ChannelRelationSessions is not null),
            (nameof(Options.StarShapesPath), options.StarShapesPath is not null),
            (nameof(Options.ChannelWingCut), options.ChannelWingCut is not null),
            (nameof(Options.ClampWingRelations), options.ClampWingRelations),
            (nameof(Options.OuterHaloPath), options.OuterHaloPath is not null),
            (nameof(Options.ChromaticWidthRatio), options.ChromaticWidthRatio is not null),
            (nameof(Options.SaturatedAtOwnShare), options.SaturatedAtOwnShare),
            (nameof(Options.SaturatedMeasured), options.SaturatedMeasured),
            (nameof(Options.BrightMeasured), options.BrightMeasured),
            (nameof(Options.SaturatedByLevel), options.SaturatedByLevel),
            (nameof(Options.HaloOverPlate), options.HaloOverPlate),
            (nameof(Options.StarBeta), options.StarBeta is not null),
            (nameof(Options.StarBetaDraw), options.StarBetaDraw is not null),
            (nameof(Options.StarWidthSpread), options.StarWidthSpread is not null),
            (nameof(Options.MaxFieldSwelling), options.MaxFieldSwelling is not null),
            (nameof(Options.StarBetaFromPhotos), options.StarBetaFromPhotos),
            (nameof(Options.ColoursFromBright), options.ColoursFromBright),
            (nameof(Options.GrainFromSensor), options.GrainFromSensor),
            (nameof(Options.GiantStars), options.GiantStars is not null),
            (nameof(Options.KeptCores), options.KeptCores),
            (nameof(Options.BurntCores), options.BurntCores is not null),
            (nameof(Options.ReflectionNebulae), options.ReflectionNebulae is not null),
            (nameof(Options.ReflectionOffset), options.ReflectionOffset is not null),
            (nameof(Options.ReflectionWideColour), options.ReflectionWideColour),
            (nameof(Options.ReflectionThroughPsf), options.ReflectionThroughPsf),
            (nameof(Options.StarSpikes), options.StarSpikes),
            (nameof(Options.SpikesByOptics), options.SpikesByOptics),
            (nameof(Options.GiantsListedBySize), options.GiantsListedBySize),
            (nameof(Options.BurntCoreStar), options.BurntCoreStar),
            (nameof(Options.SyntheticGalaxies), options.SyntheticGalaxies is not null),
            (nameof(Options.FaintStarFloor), options.FaintStarFloor is not null),
            (nameof(Options.ChannelNoiseCorrelation), options.ChannelNoiseCorrelation),
            (nameof(Options.ChannelNoiseStructure), options.ChannelNoiseStructure),
            (nameof(Options.NoiseAsRecorded), options.NoiseAsRecorded),
            (nameof(Options.Shape), options.Shape != NoiseShape.White),
        ];
        foreach (var (name, given) in drawn)
        {
            if (given)
            {
                return $"real pairs draw no star, no background and no noise, so {name} has nothing to act on";
            }
        }
        return null;
    }

    /// <summary>The file in an export's folder with one row per big clipped top of each master (<see cref="Options.BigStarPlates"/>).</summary>
    public const string BigStarTargetsFileName = "big-star-targets.jsonl";

    /// <summary>
    /// Why the big-star options (#2738) cannot be used with <paramref name="options"/>, or null: they act on real pairs only, the
    /// two thresholds need the plate store, and a threshold is a share in (0, 1).
    /// </summary>
    public static string? BigStarRefusal(Options options)
    {
        var any = options.BigStarPlates is not null || options.BigStarCoreShare is not null || options.BigStarHaloShare is not null;
        if (!any)
        {
            return null;
        }
        if (!options.RealPairs)
        {
            return "the big-star target is a real-pairs option (--background real): it chooses between the teacher's plate and the classical plate for a real star";
        }
        if (options.BigStarPlates is null)
        {
            return "--big-star-core-share and --big-star-halo-share need --big-star-plates, the classical plate store";
        }
        foreach (var (name, value) in new[] { ("--big-star-core-share", options.BigStarCoreShare), ("--big-star-halo-share", options.BigStarHaloShare) })
        {
            if (value is { } v && !(v > 0 && v < 1))
            {
                return $"{name} {v}: a share of the master's light lies in (0, 1)";
            }
        }
        return null;
    }

    /// <summary>One row of <see cref="BigStarTargetsFileName"/>: a big clipped top of a master, what each plate leaves of it and what was chosen.</summary>
    /// <param name="X">The top's centroid, frame pixels.</param>
    /// <param name="Y">See <paramref name="X"/>.</param>
    /// <param name="Radius">Equivalent radius of the top in pixels.</param>
    /// <param name="Reach">The zone's reach, <c>20 + 6 r</c>.</param>
    /// <param name="EdgesPx">The rings' edges in pixels.</param>
    /// <param name="TeacherShares">The export's plate's share of the master's light per ring.</param>
    /// <param name="ClassicalShares">The classical plate's.</param>
    /// <param name="Choice">none, teacher or classical.</param>
    /// <param name="InnerRadiusPx">The disc's radius, 0 for none.</param>
    /// <param name="KeptSpikePixels">The pixels inside the disc left out as kept spikes.</param>
    /// <param name="ExportedCells">The exported cells (x, y) whose window holds part of the disc: the planes written.</param>
    /// <param name="BakeCells">Every bake cell (x, y) whose window inside the rim holds the top's centre, the rows an <c>--extra-cells</c> list carries.</param>
    public sealed record BigStarTargetRow(
        string SessionId, double X, double Y, double Radius, double Reach,
        double TeacherCoreShare, double ClassicalCoreShare,
        double[] EdgesPx, double[] TeacherShares, double[] ClassicalShares,
        string Choice, double InnerRadiusPx, int KeptSpikePixels, int[][] ExportedCells, int[][] BakeCells);

    /// <summary>
    /// Why an export of any mode cannot go into <paramref name="outDir"/>, or null when it can: a folder holds real pairs
    /// or another export's pairs (drawn stars, noise, blur: every mode writes the same tile names and manifests), never
    /// both, since one folder is one training set and a trainer reads its masks by one rule. A folder is
    /// a real-pairs export's from the moment its mask record (<see cref="StarRemovalMasks.RuleFileName"/>) says so, which a
    /// real-pairs run writes once its plates store has opened and before its first session (a run that cannot start
    /// leaves none). From then on, with rows or without, no other export goes beside that record. A run that failed or
    /// was stopped inside a session has no row but may have left that session's tiles and masks: a drawn export let in
    /// there would write its own tiles over them and keep their masks, which <c>plate-masks</c> skips as present. So
    /// the record is never dropped for another export; the real-pairs export runs there again, or the other one takes
    /// an empty folder. A folder that <paramref name="holdsRows"/> without that record holds another export's, and
    /// takes no real pair. What this does not hold apart is two exports that are neither a real pair's (a noise export
    /// into a folder of drawn stars): that is #2510.
    /// </summary>
    internal static string? RealPairsFolderRefusal(string outDir, bool realPairs, bool holdsRows)
    {
        var record = Path.Combine(outDir, StarRemovalMasks.RuleFileName);
        var startedAsRealPairs = File.Exists(record) && File.ReadAllText(record).Trim() == nameof(StarRemovalMasks.Rule.RealStars);
        if (startedAsRealPairs)
        {
            return realPairs
                ? null
                : $"the folder is a real-pairs export's (its {StarRemovalMasks.RuleFileName} says {nameof(StarRemovalMasks.Rule.RealStars)}) and this export is not one; one folder holds one rule, so export into an empty folder";
        }
        return realPairs && holdsRows
            ? "the folder already holds another export's rows and this export writes real pairs; one folder holds one rule, so export into an empty folder"
            : null;
    }

    private static async Task<SessionResult> ExportRealPairsSessionAsync(
        Options options,
        StarsContext stars,
        string sessionId,
        IReadOnlyList<CellSpec> cells,
        HashSet<(int X, int Y)>? extraCells,
        string outTileManifest,
        string outDegManifest,
        ImmutableArray<GalaxyNuclei.Nucleus> keptNuclei,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        if (!RetainedMasterStore.TryRead(options.BakeRoot, sessionId, out var master, logger))
        {
            throw new IOException($"retained master for {sessionId} could not be read");
        }
        Image? plate = null;
        Image? unitPlate = null;
        Image? keptPlate = null;
        Image? unitMaster = null;
        Image? classical = null;
        Image? unitClassical = null;
        Image? bigStarTruth = null;
        Image? plateStretched = null;
        Image? masterStretched = null;
        Image? wellCoverage = null;
        try
        {
            if (!Image.TryReadFitsFile(stars.PlatePath(sessionId), out plate))
            {
                throw new IOException($"the starless plate of {sessionId} could not be read");
            }
            if (plate.Shape != master.Shape)
            {
                throw new InvalidOperationException($"{sessionId}: plate {plate.Shape} is not its master's shape {master.Shape}");
            }
            var slug = DatasetTileExporter.Sanitize(sessionId);
            var catalogue = await StarlessCatalogue.ReadAsync(stars.CataloguePath(sessionId), cancellationToken);
            // The width the builder fitted its stars with is the one its footprints and its kept sources were sized by.
            var field = await StarlessFieldProfile.ReadAsync(stars.ProfilePath(sessionId), cancellationToken)
                ?? throw new InvalidOperationException(
                    $"{sessionId}: the plate has no field profile ({stars.ProfilePath(sessionId)}); give the store its profiles with tianwen dataset starless-plates --profiles-only");
            var fwhm = field.Luminance.Fwhm;
            var subtractedPath = StarlessMasks.SubtractedPathFor(stars.PlatesDir, slug);
            var subtracted = SourceDetectionWriter.ReadMask(subtractedPath)
                ?? throw new IOException($"{sessionId}: the plate's subtracted footprint ({subtractedPath}) is missing or unreadable; a real pair counts only inside it");
            if (subtracted.GetLength(0) != master.Height || subtracted.GetLength(1) != master.Width)
            {
                throw new InvalidOperationException(
                    $"{sessionId}: the subtracted footprint is {subtracted.GetLength(1)} by {subtracted.GetLength(0)}, its master {master.Width} by {master.Height}");
            }
            var channels = master.ChannelCount;
            var absentPixels = EitherAbsent(master.AbsentPixels(), plate.AbsentPixels());
            var counted = RealPairMask.Counted(subtracted, catalogue, fwhm, absentPixels);

            // The well-covered stretch (Options.StretchWellCovered): its area, and only the cells inside it.
            (wellCoverage, var wellArea, var wellCells, var wellExtra) = WellCoveredCells(options, sessionId, master, cells, extraCells, logger);
            var selected = SelectCells(options, sessionId, wellCells, wellExtra, static c => (c.X, c.Y));
            var tilesDir = Path.Combine(options.OutDir, "tiles", slug);
            Directory.CreateDirectory(tilesDir);
            var stackedFrames = ReadStackCount(RetainedMasterStore.PathFor(options.BakeRoot, sessionId));
            var masterDepth = 1.0 / Math.Sqrt(Math.Max(1, stackedFrames));

            // Both sides on the MASTER's scale and stretched with one set of parameters: the master's own by default, which
            // is what inference stretches this master with, so the input tile is the tile a runner cuts from it.
            var divisor = wellArea is { } area ? master.ModelInputDivisorWithin(area) : master.ModelInputDivisor;
            unitPlate = DatasetTileExporter.ToUnitRange(plate, divisor);
            unitMaster = DatasetTileExporter.ToUnitRange(master, divisor);
            var (origMin, balances, skySlopeRatio) = StarsStretch(sessionId, master, divisor, unitPlate, options.StretchFromMaster, options.BlackPointSigma,
                options.StretchWellCovered, wellCoverage, wellArea, options.BlackPointQuantile);
            // #1658: a listed galaxy nucleus, the light this plate took there against the master, put back into the truth, and its
            // disc added to the loss mask (RealPairMask.AddNucleusDiscs: wholesale, less the zones of other kept or saturated sources
            // and the absent pixels), since the plate is a truth there now. The stretch above is the plate's as it came.
            var nucleusProfiles = NucleusProfiles(sessionId, keptNuclei, master, divisor, unitPlate, truthPlanes: null, logger);
            if (!nucleusProfiles.IsDefaultOrEmpty)
            {
                keptPlate = GalaxyNuclei.WithNucleiPutBack(unitPlate, nucleusProfiles, unitMaster);
                RealPairMask.AddNucleusDiscs(counted, nucleusProfiles, catalogue, fwhm, absentPixels);
            }
            var truthPlate = keptPlate ?? unitPlate;
            masterStretched = unitMaster.MtfStretchWith(origMin, balances);
            // #2738: a right target for each big clipped top, from the plate that takes its core. The classical plate's pixels go into
            // the truth before it is stretched, so the clean tile and its sigma tile follow; the stretch is the one above.
            BigStarFinding[] bigStars = [];
            BitMatrix? bigStarKeep = null;
            if (options.BigStarPlates is { } bigStarRoot)
            {
                var classicalPath = Path.Combine(bigStarRoot, "plates", slug + "_plate.fits");
                if (!Image.TryReadFitsFile(classicalPath, out classical))
                {
                    throw new IOException($"{sessionId}: the classical plate ({classicalPath}) is missing or unreadable; --big-star-plates gives no silent fallback");
                }
                if (classical.Shape != master.Shape)
                {
                    throw new InvalidOperationException($"{sessionId}: classical plate {classical.Shape} is not its master's shape {master.Shape}");
                }
                unitClassical = DatasetTileExporter.ToUnitRange(classical, divisor);
                var rule = BigStarRule.Default with
                {
                    CoreShare = options.BigStarCoreShare ?? BigStarRule.Default.CoreShare,
                    HaloShare = options.BigStarHaloShare ?? BigStarRule.Default.HaloShare,
                };
                var tops = BigStarTarget.FindTops(masterStretched, rule);
                if (tops.Count > 0)
                {
                    var masterMean = BigStarTarget.MeanPlane(unitMaster);
                    var teacherMean = BigStarTarget.MeanPlane(truthPlate);
                    var classicalMean = BigStarTarget.MeanPlane(unitClassical);
                    bigStars = [.. tops.Select(t => BigStarTarget.Evaluate(t, masterMean, teacherMean, classicalMean, true, master.Width, master.Height, rule))];
                    bigStarKeep = BigStarDiscs(bigStars, master.Width, master.Height, absentPixels);
                    if (bigStars.Any(static f => f.Choice == BigStarChoice.Classical))
                    {
                        bigStarTruth = WithClassicalInDiscs(truthPlate, unitClassical, bigStars, absentPixels);
                        truthPlate = bigStarTruth;
                    }
                }
                logger?.LogInformation(
                    "[degrade] {Session}: {Tops} big clipped tops, {Teacher} take the teacher's plate, {Classical} the classical plate's, {None} neither",
                    sessionId, bigStars.Length, bigStars.Count(static f => f.Choice == BigStarChoice.Teacher),
                    bigStars.Count(static f => f.Choice == BigStarChoice.Classical), bigStars.Count(static f => f.Choice == BigStarChoice.None));
            }
            plateStretched = truthPlate.MtfStretchWith(origMin, balances);
            // R16: the master's own catalogue scene, from its plate solution, which every cell's planes are drawn from.
            var catalogueScene = options.Catalogue ? await MasterSceneAsync(options, sessionId, master.Width, master.Height, logger, cancellationToken) : null;

            var tileRows = ImmutableArray.CreateBuilder<DatasetTileExporter.TileManifestRow>();
            var degRows = ImmutableArray.CreateBuilder<DegradationRow>();
            var injectionRows = ImmutableArray.CreateBuilder<InjectionRow>();
            var halfDiagonal = Math.Sqrt(((double)master.Width * master.Width) + ((double)master.Height * master.Height)) / 2.0;
            var rim = AiNafnetInputs.StitchBorderPx;
            var frame = FrameForDraw(0);
            var exportedCells = 0;
            var exportedCellList = new List<(int X, int Y, int Size)>();
            var emptyCells = 0;
            long countedInside = 0, inside = 0;
            foreach (var cell in selected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var size = cell.TileSize;
                var keep = new float[size * size];
                long cellCounted = 0, cellInside = 0;
                for (var y = 0; y < size; y++)
                {
                    var fy = cell.Y + y;
                    for (var x = 0; x < size; x++)
                    {
                        var fx = cell.X + x;
                        var counts = fx >= 0 && fy >= 0 && fx < master.Width && fy < master.Height && counted[fy, fx];
                        keep[(y * size) + x] = counts ? 1f : 0f;
                        if (x >= rim && y >= rim && x < size - rim && y < size - rim)
                        {
                            cellInside++;
                            if (counts)
                            {
                                cellCounted++;
                            }
                        }
                    }
                }
                if (cellCounted == 0)
                {
                    // Nothing of this cell would reach the loss: a batch row spent on it teaches nothing.
                    emptyCells++;
                    continue;
                }
                // The master's recorded noise, as it is: the input is the master itself, and that record is what a runner
                // reads off it for the conditioning plane.
                var calibrations = CellMasterCalibration(cell, channels, stackedFrames)
                    ?? throw new InvalidOperationException($"{sessionId}: cell x{cell.X} y{cell.Y} has no master row with a recorded calibration");
                var origin = new PixelPoint(cell.X, cell.Y);
                var cleanFile = $"x{cell.X}_y{cell.Y}_{FrameClean}{DatasetTileExporter.TileExtension}";
                var file = $"x{cell.X}_y{cell.Y}_{frame}{DatasetTileExporter.TileExtension}";
                var sigmaFile = SigmaPathFor(file);

                var cleanMad = DatasetTileExporter.WriteTile(plateStretched, origin, size, Path.Combine(tilesDir, cleanFile), sessionId);
                WriteMasterSigmaTile(truthPlate, origin, size, origMin, balances, calibrations, masterDepth, Path.Combine(tilesDir, SigmaPathFor(cleanFile)));
                DatasetTileExporter.WriteTile(masterStretched, origin, size, Path.Combine(tilesDir, file), sessionId);
                WriteMasterSigmaTile(unitMaster, origin, size, origMin, balances, calibrations, masterDepth, Path.Combine(tilesDir, sigmaFile));
                WritePlaneFile(keep, Path.Combine(tilesDir, StarRemovalMasks.KeepPathFor(file)));
                if (bigStarKeep is { } bigKeep)
                {
                    var plane = new float[size * size];
                    var any = false;
                    for (var y = 0; y < size; y++)
                    {
                        for (var x = 0; x < size; x++)
                        {
                            int fx = cell.X + x, fy = cell.Y + y;
                            if (fx >= 0 && fy >= 0 && fx < master.Width && fy < master.Height && bigKeep[fy, fx])
                            {
                                plane[(y * size) + x] = 1f;
                                any = true;
                            }
                        }
                    }
                    if (any)
                    {
                        WritePlaneFile(plane, StarRemovalMasks.BigStarPlanePath(options.OutDir, sessionId, cell.X, cell.Y));
                    }
                    exportedCellList.Add((cell.X, cell.Y, size));
                }
                // R16: the input tile's catalogue planes, its master's scene as the runner reads it for the same window, each
                // entry dropped and jittered by the draw's own stream unless the export draws them exactly (CatalogueAugment).
                bool? catalogueSolved = null;
                if (catalogueScene is not null)
                {
                    var scene = options.CatalogueAugment
                        ? CatalogueEntries.ForRealPair(catalogueScene, new Random(DrawSeed(options.Seed, sessionId, cell.X, cell.Y, 0) ^ CatalogueStream))
                        : catalogueScene;
                    WriteCatalogueTile(scene, cell.X, cell.Y, size, Path.Combine(tilesDir, file));
                    catalogueSolved = scene.Solved;
                }

                var tile = $"tiles/{slug}/{file}";
                var fieldRadius = halfDiagonal > 0
                    ? Math.Sqrt(Math.Pow(cell.X + (size / 2.0) - (master.Width / 2.0), 2) + Math.Pow(cell.Y + (size / 2.0) - (master.Height / 2.0), 2)) / halfDiagonal
                    : 0.0;
                tileRows.Add(new DatasetTileExporter.TileManifestRow(
                    Tile: $"tiles/{slug}/{cleanFile}", SessionId: sessionId, Camera: cell.Camera, Frame: FrameClean,
                    SourceFile: "", CellX: cell.X, CellY: cell.Y, TileSize: size, Channels: channels,
                    Gain: cell.Gain, ExposureSeconds: cell.ExposureSeconds, NoiseMad: cleanMad));
                tileRows.Add(new DatasetTileExporter.TileManifestRow(
                    Tile: tile, SessionId: sessionId, Camera: cell.Camera, Frame: frame,
                    SourceFile: "", CellX: cell.X, CellY: cell.Y, TileSize: size, Channels: channels,
                    Gain: cell.Gain, ExposureSeconds: cell.ExposureSeconds, NoiseMad: calibrations[0].OneSubSigmaAdu * masterDepth,
                    CatalogueVersion: catalogueScene is null ? null : CataloguePlanes.Version, CatalogueSolved: catalogueSolved));
                degRows.Add(new DegradationRow(
                    Tile: tile,
                    SessionId: sessionId,
                    Frame: frame,
                    CellX: cell.X,
                    CellY: cell.Y,
                    Draw: 0,
                    Mode: options.Mode.ToString(),
                    Shape: options.Shape.ToString(),
                    StackedFrames: stackedFrames,
                    DepthScale: masterDepth,
                    OneSubSigma: calibrations[0].OneSubSigmaAdu,
                    BackgroundLevel: calibrations[0].BackgroundAdu,
                    AdjacentDiffSigma: double.NaN,
                    ExtraFwhmPx: 0.0,
                    MoffatBeta: 0.0,
                    Elongation: 1.0,
                    PositionAngleDeg: 0.0,
                    FieldRadius: fieldRadius,
                    NoiseAnchor: "master-calibration",
                    MasterDepth: masterDepth,
                    Seed: DrawSeed(options.Seed, sessionId, cell.X, cell.Y, 0),
                    SigmaTile: $"tiles/{slug}/{sigmaFile}",
                    OneSubSigmaPerChannel: [.. calibrations.Select(static k => k.OneSubSigmaAdu)],
                    BackgroundPerChannel: [.. calibrations.Select(static k => k.BackgroundAdu)],
                    InjectedStars: 0,
                    InjectedSaturated: 0,
                    Placement: RealPairsLabel,
                    Profile: RealPairsLabel,
                    InjectionShortfall: 0,
                    Stretch: options.StretchFromMaster ? "master" : "plate",
                    StretchSkySlopeRatio: skySlopeRatio,
                    StretchBlackPointSigma: options.BlackPointSigma,
                    StretchWellCovered: options.StretchWellCovered ? true : null,
                    StretchBlackPointQuantile: options.BlackPointQuantile));
                injectionRows.Add(new InjectionRow(
                    Tile: tile, SessionId: sessionId, CellX: cell.X, CellY: cell.Y, Draw: 0,
                    Placement: RealPairsLabel, Profile: RealPairsLabel, Requested: 0, Placed: 0, SaturatedFallback: false, Stars: []));
                exportedCells++;
                countedInside += cellCounted;
                inside += cellInside;
            }

            if (options.BigStarPlates is not null)
            {
                var lines = new System.Text.StringBuilder();
                foreach (var f in bigStars)
                {
                    lines.Append(System.Text.Json.JsonSerializer.Serialize(BigStarRow(sessionId, f, exportedCellList, cells, rim), DatasetDegradationJsonContext.Default.BigStarTargetRow)).Append('\n');
                }
                await File.AppendAllTextAsync(Path.Combine(options.OutDir, BigStarTargetsFileName), lines.ToString(), cancellationToken);
            }
            var kept = catalogue.Count(static s => s.Outcome != StarFitOutcome.Subtracted);
            var saturated = catalogue.Count(static s => s.Outcome == StarFitOutcome.Subtracted && s.Saturated);
            logger?.LogInformation(
                "[degrade] {Session}: real pairs, {Cells} cells ({Empty} with no counted pixel left out); the mask counts {Share} of their pixels inside the rim; PSF {Fwhm} px, {Kept} kept sources and {Saturated} saturated stars set aside; stretched with the {Source}'s parameters",
                sessionId, exportedCells, emptyCells,
                inside > 0 ? ((double)countedInside / inside).ToString("P1", CultureInfo.InvariantCulture) : "none",
                fwhm.ToString("F2", CultureInfo.InvariantCulture), kept, saturated, options.StretchFromMaster ? "master" : "plate");

            await DatasetTileExporter.AppendManifestAsync(outTileManifest, tileRows.ToImmutable(), cancellationToken);
            await AppendInjectionsAsync(Path.Combine(options.OutDir, InjectionManifestFileName), injectionRows.ToImmutable(), cancellationToken);
            // The degradation row last: it is what marks a session done for a resume.
            await DatasetDegradationStore.AppendAsync(outDegManifest, degRows.ToImmutable(), cancellationToken);
            return new SessionResult(sessionId, exportedCells, exportedCells, exportedCells, 0.0, sw.ElapsedMilliseconds);
        }
        finally
        {
            // Always stretches of their own (MtfStretchWith), never the frames they were made from.
            masterStretched?.Release();
            plateStretched?.Release();
            keptPlate?.Release();
            bigStarTruth?.Release();
            if (unitClassical is not null && !ReferenceEquals(unitClassical, classical))
            {
                unitClassical.Release();
            }
            classical?.Release();
            if (!ReferenceEquals(unitMaster, master))
            {
                unitMaster?.Release();
            }
            if (!ReferenceEquals(unitPlate, plate))
            {
                unitPlate?.Release();
            }
            plate?.Release();
            master.Release();
            wellCoverage?.Release();
        }
    }

    // The inner discs of the findings that have a target, less their kept spikes and the absent pixels: where the big-star plane is 1.
    internal static BitMatrix BigStarDiscs(BigStarFinding[] findings, int width, int height, BitMatrix? absent)
    {
        var keep = new BitMatrix(height, width);
        foreach (var f in findings)
        {
            if (f.Choice == BigStarChoice.None)
            {
                continue;
            }
            ForDisc(f, width, height, (x, y) => keep[y, x] = absent?[y, x] != true);
            foreach (var (x, y) in f.SpikePixels)
            {
                keep[y, x] = false;
            }
        }
        return keep;
    }

    private static void ForDisc(BigStarFinding f, int width, int height, Action<int, int> visit)
    {
        var r = f.InnerRadiusPx;
        var r2 = r * r;
        for (var y = Math.Max(0, (int)Math.Floor(f.Top.Y - r)); y <= Math.Min(height - 1, (int)Math.Ceiling(f.Top.Y + r)); y++)
        {
            for (var x = Math.Max(0, (int)Math.Floor(f.Top.X - r)); x <= Math.Min(width - 1, (int)Math.Ceiling(f.Top.X + r)); x++)
            {
                double dx = x - f.Top.X, dy = y - f.Top.Y;
                if ((dx * dx) + (dy * dy) < r2)
                {
                    visit(x, y);
                }
            }
        }
    }

    // The truth with the classical plate's pixels inside each classical-chosen disc (a pixel absent from the master or NaN in the classical plate excepted).
    internal static Image WithClassicalInDiscs(Image truth, Image classical, BigStarFinding[] findings, BitMatrix? absent)
    {
        var (channels, width, height) = truth.Shape;
        var planes = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            var src = truth.GetChannelSpan(c);
            var plane = new float[height, width];
            src.CopyTo(System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref plane[0, 0], src.Length));
            planes[c] = plane;
        }
        foreach (var f in findings)
        {
            if (f.Choice != BigStarChoice.Classical)
            {
                continue;
            }
            ForDisc(f, width, height, (x, y) =>
            {
                if (absent?[y, x] == true)
                {
                    return;
                }
                for (var c = 0; c < channels; c++)
                {
                    var v = classical.GetChannelSpan(c)[(y * width) + x];
                    if (!float.IsNaN(v))
                    {
                        planes[c][y, x] = v;
                    }
                }
            });
        }
        var built = ImmutableArray.CreateBuilder<Channel>(channels);
        for (var c = 0; c < channels; c++)
        {
            float min = float.PositiveInfinity, max = float.NegativeInfinity;
            foreach (var v in planes[c])
            {
                if (!float.IsNaN(v))
                {
                    min = Math.Min(min, v);
                    max = Math.Max(max, v);
                }
            }
            if (float.IsPositiveInfinity(min))
            {
                min = max = 0f;
            }
            var source = truth.GetChannel(c);
            built.Add(new Channel(planes[c], source.Filter, min, max, source.Index));
        }
        return new Image(built.MoveToImmutable(), BitDepth.Float32, truth.Pedestal, truth.ImageMeta);
    }

    private static BigStarTargetRow BigStarRow(string sessionId, BigStarFinding f, List<(int X, int Y, int Size)> exported,
        IReadOnlyList<CellSpec> bakeCells, int rim)
    {
        var inner = f.InnerRadiusPx;
        int[][] holding = f.Choice == BigStarChoice.None
            ? []
            : [.. exported.Where(c => NearestDistance(f.Top, c.X, c.Y, c.Size) < inner).Select(static c => new[] { c.X, c.Y })];
        int[][] bake =
        [
            .. bakeCells.Where(c => f.Top.X >= c.X + rim && f.Top.X < c.X + c.TileSize - rim && f.Top.Y >= c.Y + rim && f.Top.Y < c.Y + c.TileSize - rim)
                .Select(static c => new[] { c.X, c.Y }),
        ];
        return new BigStarTargetRow(sessionId, f.Top.X, f.Top.Y, f.Top.Radius, f.Top.Reach, f.TeacherCoreShare,
            f.ClassicalShares is null ? double.NaN : f.ClassicalShares[0], f.EdgesPx, f.TeacherShares, f.ClassicalShares ?? [],
            f.Choice.ToString().ToLowerInvariant(), inner, f.SpikePixels.Count, holding, bake);
    }

    // The distance from a point to the nearest pixel of a size by size cell at (x, y).
    private static double NearestDistance(BigTop top, int x, int y, int size)
    {
        var dx = Math.Max(Math.Max(x - top.X, top.X - (x + size - 1)), 0.0);
        var dy = Math.Max(Math.Max(y - top.Y, top.Y - (y + size - 1)), 0.0);
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    // The pixels absent from either frame, or null when neither has any.
    private static BitMatrix? EitherAbsent(BitMatrix? a, BitMatrix? b)
    {
        if (a is not { } first)
        {
            return b;
        }
        if (b is not { } second)
        {
            return a;
        }
        var height = first.GetLength(0);
        var width = first.GetLength(1);
        var either = new BitMatrix(height, width);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                either[y, x] = first[y, x] || second[y, x];
            }
        }
        return either;
    }
}
