using System;
using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Imaging.StarRemoval.Scoring;

namespace TianWen.Cli;

/// <summary><c>tianwen dataset starless-check residue</c>: both sides of a starless picture, by the star list of its photo (<see cref="VisibleResidue"/>).</summary>
internal sealed partial class DatasetSubCommand
{
    private Command BuildStarlessCheckResidueCommand()
    {
        var photoArg = new Argument<string>("photo") { Description = "The stacked photo the starless pictures were made of. It must be plate-solved." };
        var platesArg = new Argument<string[]>("plates") { Description = "One or more label=starless.fits, each on the photo's scale.", Arity = ArgumentArity.OneOrMore };
        var rowsOpt = new Option<string?>("--rows")
        {
            Description = "Also write, as CSV, every place where something is still seen and every source that is no star and lost its light.",
        };
        var command = new Command("residue",
            "Both sides of a starless picture, by the star list of its photo: the stars it still shows, as the eye sees them (brighter, darker or " +
            "of another colour than the ground round them), beside how often the same test speaks up where no star is; and how much is left of " +
            "the galaxies, knots of nebula and clusters that the list says are no stars.")
        {
            Arguments = { photoArg, platesArg },
            Options = { rowsOpt },
        };
        command.SetAction((parseResult, ct) => RunResidueAsync(parseResult.Required(photoArg), parseResult.Required(platesArg), parseResult.GetValue(rowsOpt), ct));
        return command;
    }

    private async Task<int> RunResidueAsync(string photoPath, string[] plates, string? rowsPath, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var pairs = plates.Select(static p => p.Split('=', 2)).ToArray();
        if (pairs.Any(static p => p.Length != 2 || p[0].Length == 0 || p[1].Length == 0))
        {
            consoleHost.WriteError("Each picture is label=starless.fits.");
            return 1;
        }
        if (!Image.TryReadFitsFile(photoPath, out var photo, out var wcs))
        {
            consoleHost.WriteError($"Failed to read FITS file: {photoPath}");
            return 1;
        }
        var source = "";
        if (objectDb is not null)
        {
            await objectDb.InitDBAsync(waitForTycho2BulkLoad: true, cancellationToken);
        }
        var listed = await CoreCatalogue.ReadAsync(CoreCatalogueChoice.Auto, wcs, photo.Width, photo.Height, objectDb, say: line => source = line, cancellationToken);
        if (listed is null || wcs is not { } solution)
        {
            consoleHost.WriteError($"{photoPath}: {(source.Length > 0 ? source : "no star list to ask")}. Without one nothing says which of its sources are stars.");
            return 1;
        }
        if (objectDb is not null)
        {
            listed = GalaxyNuclei.WithoutNuclei(listed, objectDb, solution, photo.Width, photo.Height);
        }
        var objects = objectDb is null ? null : await CatalogueScene.FromSolutionAsync(wcs, photo.Width, photo.Height, objectDb, cancellationToken);
        var (residue, why) = await VisibleResidue.OpenAsync(photo, listed, objects, logger, cancellationToken);
        if (residue is null)
        {
            consoleHost.WriteError($"{photoPath}: {why}.");
            return 1;
        }
        var kinds = residue.Sources.ToLookup(static s => s.Kind);
        consoleHost.WriteScrollable(string.Create(CultureInfo.InvariantCulture,
            $"{Path.GetFileName(photoPath)}: {kinds[SourceKind.Star].Count()} listed stars, {kinds[SourceKind.NoStar].Count()} sources that are no stars, {kinds[SourceKind.Unsettled].Count()} the list does not settle; "
            + $"{source}; the photo's stars are {residue.Fwhm:F1} px wide, the list goes to magnitude {residue.Depth:F1} there"));
        var rows = new StringBuilder("picture,what,x,y,magnitude,significance,size_px,brightness,brightness_spreads,cast,cast_spreads,hue,left\n");
        foreach (var pair in pairs)
        {
            if (!Image.TryReadFitsFile(pair[1], out var starless))
            {
                consoleHost.WriteError($"Failed to read FITS file: {pair[1]}");
                return 1;
            }
            ResidueReading reading;
            try
            {
                reading = residue.Read(starless, cancellationToken);
            }
            catch (InvalidDataException e)
            {
                consoleHost.WriteError($"{pair[1]}: {e.Message}");
                return 1;
            }
            starless.Release();
            foreach (var line in ResidueLines(pair[0], residue, reading))
            {
                consoleHost.WriteScrollable(line);
            }
            AppendResidueRows(rows, pair[0], residue, reading);
        }
        if (rowsPath is not null)
        {
            await File.WriteAllTextAsync(rowsPath, rows.ToString(), cancellationToken);
        }
        consoleHost.WriteError(string.Create(CultureInfo.InvariantCulture, $"[starless-check] residue in {clock.Elapsed.TotalSeconds:F1} s"));
        return 0;
    }

    private static string[] ResidueLines(string label, VisibleResidue residue, ResidueReading reading)
    {
        var (sources, seen) = (residue.Sources, reading.Seen);
        int[] Those(Func<int, bool> which) => [.. Enumerable.Range(0, sources.Length).Where(which)];
        var stars = Those(i => sources[i].Kind is SourceKind.Star);
        var others = Those(i => sources[i].Kind is SourceKind.Unsettled && reading.Asked[i]);
        var noStars = Those(i => sources[i].Kind is SourceKind.NoStar && double.IsFinite(reading.Left[i]));
        string Of(string name, int[] among, Func<PhotoSource, bool> which)
        {
            var group = among.Where(i => which(sources[i])).ToArray();
            return $"{name} {group.Count(i => seen[i] is not null)} of {group.Length}";
        }
        string Hues(int[] among) => string.Join(", ", among.Select(i => seen[i]?.Hue ?? ResidueHue.None).Where(static h => h is not ResidueHue.None)
            .GroupBy(static h => h).OrderByDescending(static g => g.Count()).Select(static g => $"{g.Key.ToString().ToLowerInvariant()} {g.Count()}")) is { Length: > 0 } hues ? hues : "none";
        var count = stars.Count(i => seen[i] is not null);
        return
        [
            string.Create(CultureInfo.InvariantCulture,
                $"{label,-12} {count} of {stars.Length} listed stars still seen, {100.0 * count / Math.Max(1, stars.Length):F2} % (a clean picture would read about {stars.Sum(i => reading.Chance[i]):F1} of them so): "
                + $"{Of("burnt out", stars, static s => s.IsBurntOut)}, {Of("to magnitude 12", stars, static s => !s.IsBurntOut && s.Magnitude < 12)}, {Of("12 to 14", stars, static s => !s.IsBurntOut && s.Magnitude is >= 12 and < 14)}, "
                + $"{Of("14 to 16", stars, static s => !s.IsBurntOut && s.Magnitude is >= 14 and < 16)}, {Of("fainter", stars, static s => !s.IsBurntOut && s.Magnitude >= 16)}; "
                + $"{Of("on bright ground", stars, static s => s.IsOnBrightGround)}; by their colour {Hues(stars)}"),
            $"{label,-12} {Of("of the other sources it took out still seen", others, static _ => true)}, {Of("on bright ground", others, static s => s.IsOnBrightGround)}; by their colour {Hues(others)}",
            $"{label,-12} of {noStars.Length} sources that are no stars {noStars.Count(i => reading.Left[i] >= ResidueReading.KeptShare)} keep four fifths of their light and more, "
                + $"{noStars.Count(i => reading.Left[i] < ResidueReading.LostShare)} lost more than four fifths",
        ];
    }

    private static void AppendResidueRows(StringBuilder rows, string label, VisibleResidue residue, ResidueReading reading)
    {
        for (var i = 0; i < residue.Sources.Length; i++)
        {
            var s = residue.Sources[i];
            if (reading.Seen[i] is { } spot)
            {
                rows.Append(CultureInfo.InvariantCulture,
                    $"{label},{(s.Kind is SourceKind.Star ? "star" : "other")},{s.X:F1},{s.Y:F1},{s.Magnitude:F2},{s.Significance:F0},{spot.SizePx:F1},{spot.Brightness:F3},{spot.BrightnessSpreads:F1},{spot.Cast:F3},{spot.CastSpreads:F1},{spot.Hue},{reading.Left[i]:F3}\n");
            }
            else if (s.Kind is SourceKind.NoStar && reading.Left[i] < ResidueReading.LostShare)
            {
                rows.Append(CultureInfo.InvariantCulture, $"{label},no star,{s.X:F1},{s.Y:F1},{s.Magnitude:F2},{s.Significance:F0},,,,,,,{reading.Left[i]:F3}\n");
            }
        }
    }
}
