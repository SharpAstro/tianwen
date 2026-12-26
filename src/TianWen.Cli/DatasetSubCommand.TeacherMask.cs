using System;
using System.CommandLine;
using System.Globalization;
using System.IO;
using System.Linq;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.Cli;

/// <summary>
/// <c>tianwen dataset teacher-mask</c>: the teacher pairs' loss mask in our own code (#2738), the keep file and sidecar the
/// trainer's <c>--extra-keep</c> reads. It was <c>training/star-removal/teacher_masks.py</c>.
/// </summary>
internal sealed partial class DatasetSubCommand
{
    private Command BuildTeacherMaskCommand()
    {
        var defaults = TeacherMaskRule.Default;
        var cacheOpt = new Option<string>("--cache") { Description = "The teacher's cache folder (meta.json and tiles.f16), only read.", Required = true };
        var ellipsesOpt = new Option<string>("--ellipses") { Description = "The catalogued galaxies' ellipses (galaxy-nuclei --ellipses-out).", Required = true };
        var nucleiOpt = new Option<string[]>("--nuclei")
        {
            Description = "One or more nuclei lists (galaxy-nuclei --out): the discs about them are put back.",
            AllowMultipleArgumentsPerToken = true,
            DefaultValueFactory = _ => [],
        };
        var outOpt = new Option<string>("--out", "-o") { Description = "The keep file to write ([cells, draws, 256, 256] uint8); OUT.json beside it.", Required = true };
        var scaleOpt = new Option<double>("--galaxy-scale") { Description = "A galaxy's ellipse is grown this many times.", DefaultValueFactory = _ => defaults.GalaxyScale };
        var minSemiOpt = new Option<double>("--min-semi-px") { Description = "A grown semi-axis is at least this.", DefaultValueFactory = _ => defaults.MinSemiPx };
        var keepOpt = new Option<double>("--nucleus-keep-px") { Description = "The disc about a listed nucleus inside an ellipse that stays counted.", DefaultValueFactory = _ => defaults.NucleusKeepPx };
        var maxSemiOpt = new Option<double>("--max-semi-px")
        {
            Description = "A galaxy whose semi-major axis passes this is the frame resolved into stars and is left alone.",
            DefaultValueFactory = _ => defaults.MaxSemiPx,
        };
        var levelOpt = new Option<double>("--top-level") { Description = "A clipped top is the brightest channel at this or over.", DefaultValueFactory = _ => defaults.TopLevel };
        var radiusOpt = new Option<double>("--top-radius") { Description = "A top counts from this equivalent radius.", DefaultValueFactory = _ => defaults.TopRadius };
        var reachOpt = new Option<string>("--star-reach")
        {
            Description = "reach0,reach_per: the disc about a top of radius r is reach0 + reach_per * r.",
            DefaultValueFactory = _ => "20,6",
        };
        var bigStarOpt = new Option<string?>("--big-star-export")
        {
            Description = "A real-pairs export folder made with --big-star-plates: where a cell has a big-star plane, those pixels count again " +
                          "inside the star zones (galaxy pixels stay out). Off by default.",
        };
        var excludeOpt = new Option<string?>("--exclude")
        {
            Description = "TSV of session, frame x, frame y, radius px, name: every cell of that session whose window comes within the radius " +
                          "of the position is left out whole. A session the cache lacks is refused. Off by default.",
        };
        var command = new Command("teacher-mask",
            "The teacher pairs' loss mask (R14, #2738): the catalogued galaxies' grown ellipses and the zones round big clipped stars, " +
            "packed apart from the cache for the trainer's --extra-keep (was teacher_masks.py).")
        {
            Options = { cacheOpt, ellipsesOpt, nucleiOpt, outOpt, scaleOpt, minSemiOpt, keepOpt, maxSemiOpt, levelOpt, radiusOpt, reachOpt, bigStarOpt, excludeOpt },
        };
        command.SetAction((parseResult, ct) =>
        {
            var reach = parseResult.Required(reachOpt);
            var parts = reach.Split(',');
            if (parts.Length != 2
                || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var reach0)
                || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var reachPer))
            {
                consoleHost.WriteError("--star-reach is reach0,reach_per, two numbers.");
                return System.Threading.Tasks.Task.FromResult(1);
            }
            var cache = parseResult.Required(cacheOpt);
            var outPath = parseResult.Required(outOpt);
            if (Path.GetFullPath(outPath).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(cache)) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
            {
                consoleHost.WriteError("--out is inside the cache folder; the cache is never written to.");
                return System.Threading.Tasks.Task.FromResult(1);
            }
            var rule = new TeacherMaskRule(parseResult.GetValue(scaleOpt), parseResult.GetValue(minSemiOpt), parseResult.GetValue(keepOpt),
                parseResult.GetValue(maxSemiOpt), parseResult.GetValue(levelOpt), parseResult.GetValue(radiusOpt), reach0, reachPer);
            BigStarExport? bigStar = null;
            if (parseResult.GetValue(bigStarOpt) is { Length: > 0 } exportFolder)
            {
                var tiles = Path.Combine(Path.GetFullPath(exportFolder), "tiles");
                bigStar = new BigStarExport(exportFolder,
                    session => Directory.Exists(Path.Combine(tiles, TianWen.AI.Imaging.DatasetTileExporter.Sanitize(session))),
                    (session, x, y) => TianWen.AI.Imaging.StarRemovalMasks.BigStarPlanePath(exportFolder, session, x, y));
            }
            TeacherMaskStats stats;
            try
            {
                stats = TeacherMaskRun.Run(cache, parseResult.Required(ellipsesOpt), parseResult.GetValue(nucleiOpt) ?? [], outPath, rule, reach,
                    line => consoleHost.WriteScrollable(line), ct, bigStar, parseResult.GetValue(excludeOpt));
            }
            catch (InvalidDataException ex)
            {
                consoleHost.WriteError(ex.Message);
                return System.Threading.Tasks.Task.FromResult(1);
            }
            consoleHost.WriteScrollable(stats.Summary());
            consoleHost.WriteScrollable($"written {outPath} and {outPath}.json");
            return System.Threading.Tasks.Task.FromResult(0);
        });
        return command;
    }

    /// <summary><c>tianwen dataset teacher-mask-knots</c>: a teacher mask with the small galaxies and knots of nebula left out that the truth plates' builder
    /// keeps (<see cref="TeacherMaskKnots"/>, #2948).</summary>
    private Command BuildTeacherMaskKnotsCommand()
    {
        var cacheOpt = new Option<string>("--cache") { Description = "The teacher's cache folder, only read.", Required = true };
        var keepOpt = new Option<string>("--keep") { Description = "The mask to start from (teacher-mask's --out, its .json beside it), only read.", Required = true };
        var platesOpt = new Option<string[]>("--plates")
        {
            Description = "The stores with the truth plates' star tables (dataset starless-plates --out) of the very stacks that the pairs were cut from; the first that has a photo's is taken.",
            AllowMultipleArgumentsPerToken = true,
            Required = true,
        };
        var outOpt = new Option<string>("--out", "-o") { Description = "The mask to write, outside the cache folder and not --keep; OUT.json beside it.", Required = true };
        var command = new Command("teacher-mask-knots",
            "Leave out of a teacher mask what the truth plates keep because the star catalogue has no star there, small galaxies and knots of nebula: "
            + "the older models whose pictures are the pairs' answers took them for stars.")
        {
            Options = { cacheOpt, keepOpt, platesOpt, outOpt },
        };
        command.SetAction(async (parseResult, ct) =>
        {
            try
            {
                var outPath = parseResult.Required(outOpt);
                var stats = await TeacherMaskKnots.LeaveOutAsync(parseResult.Required(cacheOpt), parseResult.Required(keepOpt), parseResult.Required(platesOpt), outPath, ct);
                consoleHost.WriteScrollable(string.Create(CultureInfo.InvariantCulture,
                    $"{stats.Knots} sources that are no stars on {stats.KnotCells} of {stats.Cells} cells, {stats.Px} px out of the loss; written {outPath} and {outPath}.json"));
                return 0;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                consoleHost.WriteError(ex.Message);
                return 1;
            }
        });
        return command;
    }
}
