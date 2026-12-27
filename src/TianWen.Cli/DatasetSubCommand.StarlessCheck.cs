using System;
using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval.Scoring;

namespace TianWen.Cli;

/// <summary>
/// <c>tianwen dataset starless-check</c>: the star remover scorecard's measures, in our own code (#2693). Each sub-verb
/// prints the lines the Python measure it replaces printed, in the same wording, so <c>score_whole.py</c> parses them as
/// before and a scored folder's log reads the same: <c>stars</c> was <c>remover_check2.py</c>, <c>glow</c> was
/// <c>glow_ring.py</c>, <c>planted</c> was <c>plant_read.py</c> and <c>dig</c> was <c>dig_read.py</c>; <c>residue</c> never had one.
/// </summary>
internal sealed partial class DatasetSubCommand
{
    private Command BuildStarlessCheckCommand()
        => new("starless-check",
            "The star remover scorecard's measures of a starless plate against its input master (#2693), printed in the wording " +
            "training/star-removal/score_whole.py parses.")
        {
            Subcommands = { BuildStarlessCheckStarsCommand(), BuildStarlessCheckGlowCommand(), BuildStarlessCheckPlantedCommand(), BuildStarlessCheckDigCommand(), BuildStarlessCheckResidueCommand() },
        };

    private Command BuildStarlessCheckDigCommand()
    {
        var setOpt = new Option<string>("--set")
        {
            Description = "The dig set (JSON): masters, a list of {name, path}; arms, a list of {label, plates}, plates naming each " +
                          "master's plate by the master's name; and optionally watch, a list of {name, master, x, y}. Every input is " +
                          "named by a path (a relative one resolves against the set file's folder).",
            Required = true,
        };
        var rowsOpt = new Option<string?>("--rows")
        {
            Description = "Also write every star's row, per arm, as JSON (master, ground, x, y, peak, [R, G, B, grey], colour).",
        };
        var command = new Command("dig",
            "The dig a remover leaves where a bright star of the input was: per bright, isolated star, the plate's disc (r <= 8 px) " +
            "against the plane fitted to its 22-40 px ring, in the ring's sigma, a dig negative. The smooth and gradient tables, " +
            "the colour thirds, the brightest tenth of smooth-ground stars over every master, and the watched stars (was dig_read.py).")
        {
            Options = { setOpt, rowsOpt },
        };
        command.SetAction((parseResult, _) => System.Threading.Tasks.Task.FromResult(RunDig(parseResult.Required(setOpt), parseResult.GetValue(rowsOpt))));
        return command;
    }

    private int RunDig(string setPath, string? rowsPath)
    {
        var clock = Stopwatch.StartNew();
        DigRead read;
        if (rowsPath is not null && string.IsNullOrWhiteSpace(rowsPath))
        {
            consoleHost.WriteError("--rows needs a file path");
            return 1;
        }
        FileStream? rows = null;
        var createdRows = false;
        try
        {
            var set = DigSet.Load(setPath);
            if (rowsPath is not null)
            {
                // Prove the path is writable before the long read, without truncating a file an earlier run left:
                // it is truncated only when the rows are written, and a file this run created is removed on failure.
                var existed = File.Exists(rowsPath);
                rows = new FileStream(rowsPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
                createdRows = !existed;
            }
            read = BrightStarDig.Run(set, progress: line => consoleHost.WriteError($"[starless-check] {line}"));
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            rows?.Dispose();
            if (createdRows && rowsPath is not null)
            {
                try
                {
                    File.Delete(rowsPath);
                }
                catch (Exception d) when (d is IOException or UnauthorizedAccessException)
                {
                    consoleHost.WriteError(d.Message);
                }
            }
            consoleHost.WriteError(e.Message);
            return 1;
        }
        foreach (var line in read.Lines)
        {
            consoleHost.WriteScrollable(line);
        }
        if (rows is not null)
        {
            using (rows)
            {
                rows.SetLength(0);
                BrightStarDig.WriteRows(read, rows);
            }
        }
        consoleHost.WriteError(string.Create(CultureInfo.InvariantCulture, $"[starless-check] dig in {clock.Elapsed.TotalSeconds:F1} s"));
        return 0;
    }

    private Command BuildStarlessCheckPlantedCommand()
    {
        var setOpt = new Option<string>("--set")
        {
            Description = "The plant set (JSON): label, master, masterPlate and seeds, a list of {seed, planted, plants, plate}. " +
                          "Every input is named by a path (a relative one resolves against the set file's folder).",
            Required = true,
        };
        var command = new Command("planted",
            "How much of each planted star a remover took, by where it was planted: the taken share per plant, bright nebula " +
            "beside dark sky, and the guard line (was plant_read.py).")
        {
            Options = { setOpt },
        };
        command.SetAction((parseResult, _) => System.Threading.Tasks.Task.FromResult(RunPlanted(parseResult.Required(setOpt))));
        return command;
    }

    private int RunPlanted(string setPath)
    {
        var clock = Stopwatch.StartNew();
        string[] lines;
        try
        {
            lines = PlantedStarRead.Run(PlantSet.Load(setPath));
        }
        catch (InvalidDataException e)
        {
            consoleHost.WriteError(e.Message);
            return 1;
        }
        foreach (var line in lines)
        {
            consoleHost.WriteScrollable(line);
        }
        consoleHost.WriteError(string.Create(CultureInfo.InvariantCulture, $"[starless-check] planted in {clock.Elapsed.TotalSeconds:F1} s"));
        return 0;
    }

    private Command BuildStarlessCheckStarsCommand()
    {
        var masterArg = new Argument<string>("master") { Description = "The input master (three planes, or one read as three)." };
        var workArg = new Argument<string>("work")
        {
            Description = "Folder the input's per-plane background, noise and source table are written to (<stem>_c<n>.background.fits, " +
                          ".rms.fits, .sources.csv), which the Gaia checks read.",
        };
        var platesArg = new Argument<string[]>("plates") { Description = "One or more label=starless.fits.", Arity = ArgumentArity.OneOrMore };
        var workersOpt = new Option<int>("--workers")
        {
            Description = "Threads for the blotch band-pass's 25 px median. Default: half the cores, at most 8.",
            DefaultValueFactory = _ => Math.Clamp(Environment.ProcessorCount / 2, 1, 8),
        };
        var command = new Command("stars",
            "Per star, the plate against the input's own background in the noise map's sigma: flat, dug or left by band and " +
            "background, crowded stars, the flux taken from isolated stars, the field light taken per cell, and the blotch " +
            "structure and level per cell (was remover_check2.py).")
        {
            Arguments = { masterArg, workArg, platesArg },
            Options = { workersOpt },
        };
        command.SetAction(async (parseResult, ct) =>
        {
            var master = parseResult.Required(masterArg);
            var work = parseResult.Required(workArg);
            var plates = parseResult.Required(platesArg);
            var pairs = plates.Select(static p => p.Split('=', 2)).ToArray();
            if (pairs.Any(static p => p.Length != 2 || p[0].Length == 0 || p[1].Length == 0))
            {
                consoleHost.WriteError("Each plate is label=starless.fits.");
                return 1;
            }
            if (!Image.TryReadFitsFile(master, out var input))
            {
                consoleHost.WriteError($"Failed to read FITS file: {master}");
                return 1;
            }
            var clock = Stopwatch.StartNew();
            var check = StarCheckInput.Detect(input, Path.GetFileName(master));
            var detected = clock.Elapsed;
            var stem = Path.GetFileNameWithoutExtension(master);
            await check.WriteMapsAsync(work, stem, ct);
            consoleHost.WriteError(string.Create(CultureInfo.InvariantCulture,
                $"[starless-check] {master}: detected on three planes in {detected.TotalSeconds:F1} s, maps written to {work}"));
            consoleHost.WriteScrollable(StarlessStarCheck.Header(check));
            foreach (var pair in pairs)
            {
                if (!Image.TryReadFitsFile(pair[1], out var plate))
                {
                    consoleHost.WriteError($"Failed to read FITS file: {pair[1]}");
                    return 1;
                }
                foreach (var line in StarlessStarCheck.Lines(check, pair[0], plate, parseResult.GetValue(workersOpt)))
                {
                    consoleHost.WriteScrollable(line);
                }
            }
            consoleHost.WriteError(string.Create(CultureInfo.InvariantCulture, $"[starless-check] stars in {clock.Elapsed.TotalSeconds:F1} s"));
            return 0;
        });
        return command;
    }

    private Command BuildStarlessCheckGlowCommand()
    {
        var masterArg = new Argument<string>("master") { Description = "The input master (a mono master is read as three copies of its plane)." };
        var plateArg = new Argument<string?>("plate") { Description = "The starless plate.", Arity = ArgumentArity.ZeroOrOne };
        var thresholdOpt = new Option<string?>("--threshold")
        {
            Description = "tR,tG,tB: the per-channel threshold of the share, fixed once per master with --derive-threshold.",
        };
        var deriveOpt = new Option<bool>("--derive-threshold")
        {
            Description = "Read the INPUT's own halo and print the thresholds (a share of its median per channel).",
        };
        var fractionOpt = new Option<double>("--derive-fraction")
        {
            Description = "The threshold as this share of the input's median. Default 0.1.",
            DefaultValueFactory = _ => GlowRing.DefaultDeriveFraction,
        };
        var command = new Command("glow",
            "The glow left round each bright clipped, isolated star of the input: the plate's excess over its 45-60 px ring summed " +
            "over 10-30 px, in the export's stretch and the master's noise sigma; median, 90th percentile and the share over the " +
            "threshold per channel (was glow_ring.py).")
        {
            Arguments = { masterArg, plateArg },
            Options = { thresholdOpt, deriveOpt, fractionOpt },
        };
        command.SetAction((parseResult, _) => System.Threading.Tasks.Task.FromResult(RunGlow(
            parseResult.Required(masterArg), parseResult.GetValue(plateArg), parseResult.GetValue(thresholdOpt),
            parseResult.GetValue(deriveOpt), parseResult.GetValue(fractionOpt))));
        return command;
    }

    private int RunGlow(string master, string? platePath, string? threshold, bool derive, double fraction)
    {
        if (!Image.TryReadFitsFile(master, out var input))
        {
            consoleHost.WriteError($"Failed to read FITS file: {master}");
            return 1;
        }
        if (derive)
        {
            var own = GlowRing.Measure(input, input);
            if (own.Stars.IsEmpty)
            {
                consoleHost.WriteError("no bright clipped isolated stars found in the master");
                return 1;
            }
            foreach (var line in GlowRing.DeriveThreshold(own, fraction).Lines)
            {
                consoleHost.WriteScrollable(line);
            }
            return 0;
        }
        if (platePath is null || threshold is null)
        {
            consoleHost.WriteError("Give a plate and --threshold, or --derive-threshold.");
            return 1;
        }
        var parts = threshold.Split(',');
        var thresholds = new double[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out thresholds[i]))
            {
                thresholds = [];
                break;
            }
        }
        if (thresholds.Length != 3)
        {
            consoleHost.WriteError("--threshold needs three numbers, tR,tG,tB.");
            return 1;
        }
        if (!Image.TryReadFitsFile(platePath, out var plate))
        {
            consoleHost.WriteError($"Failed to read FITS file: {platePath}");
            return 1;
        }
        var measurement = GlowRing.Measure(input, plate);
        if (measurement.Stars.IsEmpty)
        {
            consoleHost.WriteError("no bright clipped isolated stars found in the master");
            return 1;
        }
        foreach (var line in GlowRing.Lines(measurement, thresholds))
        {
            consoleHost.WriteScrollable(line);
        }
        return 0;
    }
}
