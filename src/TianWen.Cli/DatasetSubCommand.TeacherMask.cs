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
                    (session, x, y) => TianWen.AI.Imaging.StarRemovalMasks.BigStarPathFor(Path.Combine(tiles,
                        TianWen.AI.Imaging.DatasetTileExporter.Sanitize(session),
                        $"x{x}_y{y}_{TianWen.AI.Imaging.DatasetDegradationExporter.FrameForDraw(0)}{TianWen.AI.Imaging.DatasetTileExporter.TileExtension}")));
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
}
