using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging.StarRemoval;

namespace BakeGalaxySources;

/// <summary>
/// Bakes <c>galaxy_sources.gz</c> (<see cref="GalaxySourceTable"/>): of every catalogued galaxy of <see cref="LeastArcmin"/> and more, what Gaia DR3 lists
/// inside it and is a part of it, not a star of ours in front. The README says how the two are told apart and what the last run found.
/// </summary>
internal static class Program
{
    /// <summary>The smallest galaxy asked about, its long axis in arc minutes: in a smaller one a photo shows no knots.</summary>
    private const double LeastArcmin = 2.0;

    /// <summary>The largest: the Magellanic Clouds, whose own stars show one by one, are larger and stay out.</summary>
    private const double MostArcmin = 240.0;

    // How far beside a galaxy the sky is read, in half lengths of it, and where that sky begins.
    private const double Reach = 1.6;
    private const double SkyFrom = 1.25;
    private const double LeastReachArcmin = 4.0;

    // The service cuts a long answer short and a long question off: a large galaxy is asked about in cones.
    private const double ConeArcmin = 30.0;

    // A parallax or a motion of this many times its error is a star of ours.
    private const double Moves = 5.0;

    // The light of a source's two colour spectra over its light in the picture; a point's is 1.2 to 1.3. Gaia reads the spectra over 3.5 arc seconds.
    private const double Extended = 1.6;

    // How many times its error a source's place is off from any one point's.
    private const double NoPoint = 5.0;

    // Of the bright ones one in five was a star of ours by these words alone. Gaia's own class of a single star leaves one in a hundred.
    private const double BrightG = 17.0;
    private const double SingleStar = 0.5;

    // Beside a bright star Gaia lists false companions, faint, without a motion and with the star's own light in their spectra: so near a star of ours that is
    // no fainter by more than half a magnitude nothing is taken for the galaxy's, or the star itself would come off the list with it.
    private const double BesideAStarArcsec = 1.5;
    private const double BesideAStarMagnitudes = 0.5;

    // A galaxy is taken by the first rule by which at most this share of what it finds is there by chance.
    private const double MostByChance = 0.25;

    private static readonly string[] Columns =
        ["RA_ICRS", "DE_ICRS", "Gmag", "Plx", "e_Plx", "pmRA", "e_pmRA", "pmDE", "e_pmDE", "E(BP/RP)", "sepsi", "PSS"];

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };

    private sealed record Galaxy(string Name, double Ra, double Dec, double Major, double Minor, double Angle);

    private readonly record struct Source(double Ra, double Dec, double G, double Parallax, double Motion, double Excess, double Noise, double Single)
    {
        public bool IsStill => !(Parallax > Moves) && !(Motion > Moves);

        public bool IsNoPoint => !(Excess <= Extended) || Noise > NoPoint;
    }

    private static readonly (string Name, Func<Source, bool> Takes)[] Rules =
    [
        ("still and no point", static s => s.IsStill && s.IsNoPoint && (s.G >= BrightG || s.Single < SingleStar)),
        ("the same, and no single star by Gaia's own class", static s => s.IsStill && s.IsNoPoint && s.Single < SingleStar),
    ];

    private static async Task<int> Main(string[] args)
    {
        string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
        if (args is ["--list"])
        {
            foreach (var g in GalaxiesOf(await CatalogueAsync(default)))
            {
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{g.Name}\t{g.Ra:F5}\t{g.Dec:F5}\t{g.Major:F2}\t{g.Minor:F2}\t{g.Angle:F0}"));
            }
            return 0;
        }
        if (Option("--output") is not { } output || Option("--cache") is not { } cache)
        {
            Console.Error.WriteLine("usage: BakeGalaxySources --output <path to galaxy_sources.gz> --cache <folder for Gaia's answers> [--only NGC5236,NGC5128]\n       BakeGalaxySources --list");
            return 2;
        }
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("bake-galaxy-sources");
        Directory.CreateDirectory(cache);

        var galaxies = GalaxiesOf(await CatalogueAsync(stop.Token));
        if (Option("--only")?.Split(',') is { } only)
        {
            galaxies = [.. galaxies.Where(g => only.Contains(g.Name))];
        }
        Console.Error.WriteLine($"{galaxies.Count} galaxies of {LeastArcmin} arc minutes and more");

        var answers = new (Galaxy Galaxy, IReadOnlyList<Source>? Sources)[galaxies.Count];
        var done = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, galaxies.Count), new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = stop.Token }, async (i, ct) =>
        {
            answers[i] = (galaxies[i], await SourcesRoundAsync(galaxies[i], cache, ct));
            if (Interlocked.Increment(ref done) % 100 == 0)
            {
                Console.Error.WriteLine($"{done} of {galaxies.Count}");
            }
        });
        if (answers.Where(static a => a.Sources is null).Select(static a => a.Galaxy.Name).ToArray() is { Length: > 0 } missing)
        {
            // A table that leaves a galaxy out for a request that failed would say its knots are stars.
            Console.Error.WriteLine($"no answer for {missing.Length} galaxies, run again to ask for those alone: {string.Join(", ", missing.Take(20))}");
            return 1;
        }

        var places = new HashSet<(double, double)>();
        var rows = new List<(Galaxy Galaxy, int Rule, int Own, double Chance)>();
        foreach (var (galaxy, sources) in answers)
        {
            var (rule, own, chance) = Read(galaxy, sources ?? []);
            rows.Add((galaxy, rule, own.Count, chance));
            if (rule >= 0)
            {
                places.UnionWith(own.Select(static s => (s.Ra, s.Dec)));
            }
        }
        var temporary = output + ".new";
        await using (var file = File.Create(temporary))
        {
            GalaxySourceTable.Write(file, places);
        }
        File.Move(temporary, output, overwrite: true);
        Report(rows, places.Count, new FileInfo(output).Length);
        return 0;
    }

    private static async Task<CelestialObjectDB> CatalogueAsync(CancellationToken ct)
    {
        var db = new CelestialObjectDB();
        await db.InitDBAsync(waitForTycho2BulkLoad: false, ct);
        return db;
    }

    private static List<Galaxy> GalaxiesOf(CelestialObjectDB db)
    {
        var galaxies = new Dictionary<(int, int), Galaxy>();
        foreach (var index in db.AllObjectIndices)
        {
            if (!db.TryLookupByIndex(index, out var o) || !GalaxyNuclei.GalaxyTypes.Contains(o.ObjectType) || double.IsNaN(o.RA) || double.IsNaN(o.Dec)
                || !db.TryGetShape(index, out var shape) || (double)shape.MajorAxis is not (>= LeastArcmin and < MostArcmin))
            {
                continue;
            }
            // One galaxy is listed under each of its names.
            var (major, minor) = ((double)shape.MajorAxis, (double)shape.MinorAxis);
            galaxies.TryAdd(((int)Math.Round(o.RA * 15 * 360), (int)Math.Round(o.Dec * 360)), new Galaxy(o.Index.ToCanonical().Replace(" ", "", StringComparison.Ordinal), o.RA * 15, o.Dec,
                major, minor > 0 ? minor : major, Half.IsNaN(shape.PositionAngle) ? 0 : (double)shape.PositionAngle));
        }
        return [.. galaxies.Values.OrderByDescending(static g => g.Major).ThenBy(static g => g.Name, StringComparer.Ordinal)];
    }

    private static double ReachOf(Galaxy galaxy) => Math.Max(LeastReachArcmin, Reach * galaxy.Major / 2);

    private static (int Rule, List<Source> Own, double Chance) Read(Galaxy galaxy, IReadOnlyList<Source> sources)
    {
        var stars = sources.Where(static s => !s.IsStill).OrderBy(static s => s.Dec).ToArray();
        var declinations = Array.ConvertAll(stars, static s => s.Dec);
        bool IsBesideAStar(Source source)
        {
            const double reach = BesideAStarArcsec / 3600;
            var first = Array.BinarySearch(declinations, source.Dec - reach);
            for (var i = first < 0 ? ~first : first; i < stars.Length && stars[i].Dec <= source.Dec + reach; i++)
            {
                var across = Math.IEEERemainder(stars[i].Ra - source.Ra, 360) * Math.Cos(double.DegreesToRadians(source.Dec));
                var up = stars[i].Dec - source.Dec;
                if (stars[i].G < source.G + BesideAStarMagnitudes && (across * across) + (up * up) < reach * reach)
                {
                    return true;
                }
            }
            return false;
        }
        var (sin, cos) = Math.SinCos(double.DegreesToRadians(galaxy.Angle));
        var inside = new List<Source>();
        var beside = new List<Source>();
        foreach (var source in sources)
        {
            var east = Math.IEEERemainder(source.Ra - galaxy.Ra, 360) * Math.Cos(double.DegreesToRadians(galaxy.Dec)) * 60;
            var north = (source.Dec - galaxy.Dec) * 60;
            var along = ((east * sin) + (north * cos)) / (galaxy.Major / 2);
            var across = ((east * cos) - (north * sin)) / (galaxy.Minor / 2);
            var out2 = (along * along) + (across * across);
            if (out2 <= 1)
            {
                inside.Add(source);
            }
            else if (out2 > SkyFrom * SkyFrom && (east * east) + (north * north) < ReachOf(galaxy) * ReachOf(galaxy))
            {
                beside.Add(source);
            }
        }
        var area = galaxy.Major * galaxy.Minor / 4;
        var share = area / ((ReachOf(galaxy) * ReachOf(galaxy)) - (area * SkyFrom * SkyFrom));
        for (var rule = 0; rule < Rules.Length; rule++)
        {
            bool Takes(Source source) => Rules[rule].Takes(source) && !IsBesideAStar(source);
            var own = inside.Where(Takes).ToList();
            var chance = beside.Count(Takes) * share;
            if (own.Count > 0 && chance <= MostByChance * own.Count)
            {
                return (rule, own, chance);
            }
        }
        return (-1, inside.Where(Rules[0].Takes).ToList(), beside.Count(Rules[0].Takes) * share);
    }

    /// <summary>What Gaia lists round a galaxy, from the cache or the service; null where the service gave no answer.</summary>
    private static async Task<IReadOnlyList<Source>?> SourcesRoundAsync(Galaxy galaxy, string cache, CancellationToken ct)
    {
        var file = Path.Combine(cache, galaxy.Name + ".tsv");
        if (File.Exists(file))
        {
            return [.. File.ReadLines(file).Select(static line => line.Split('\t')).Select(static f => new Source(N(f[0]), N(f[1]), N(f[2]), N(f[3]), N(f[4]), N(f[5]), N(f[6]), N(f[7])))];
        }
        var found = new Dictionary<(double, double), Source>();
        foreach (var (ra, dec, radius) in ConesOver(galaxy))
        {
            if (await ConeAsync(ra, dec, radius, ct) is not { } cone)
            {
                return null;
            }
            foreach (var source in cone)
            {
                found[(source.Ra, source.Dec)] = source;
            }
        }
        var temporary = file + ".new";
        await File.WriteAllLinesAsync(temporary, found.Values.Select(static s => string.Join('\t',
            new[] { s.Ra, s.Dec, s.G, s.Parallax, s.Motion, s.Excess, s.Noise, s.Single }.Select(static v => v.ToString("R", CultureInfo.InvariantCulture)))), ct);
        File.Move(temporary, file, overwrite: true);
        return [.. found.Values];
    }

    private static IEnumerable<(double Ra, double Dec, double Radius)> ConesOver(Galaxy galaxy)
    {
        var reach = ReachOf(galaxy);
        if (reach <= ConeArcmin)
        {
            yield return (galaxy.Ra, galaxy.Dec, reach);
            yield break;
        }
        // Circles on a hexagonal grid that leaves no gap.
        var (across, down) = (ConeArcmin * Math.Sqrt(3), ConeArcmin * 1.5);
        var most = (int)Math.Ceiling(reach / down) + 1;
        for (var row = -most; row <= most; row++)
        {
            for (var column = -most; column <= most; column++)
            {
                var (x, y) = ((column + ((row & 1) * 0.5)) * across, row * down);
                if (Math.Sqrt((x * x) + (y * y)) < reach + ConeArcmin)
                {
                    var dec = galaxy.Dec + (y / 60);
                    yield return (galaxy.Ra + (x / 60 / Math.Cos(double.DegreesToRadians(dec))), dec, ConeArcmin);
                }
            }
        }
    }

    private static async Task<List<Source>?> ConeAsync(double ra, double dec, double radius, CancellationToken ct)
    {
        var uri = string.Create(CultureInfo.InvariantCulture, $"https://vizier.cfa.harvard.edu/viz-bin/asu-tsv?-source=I/355/gaiadr3&-c={(ra + 360) % 360:F5}{dec:+0.00000;-0.00000}&-c.r={radius:F2}&-c.u=arcmin")
            + "&Gmag=" + Uri.EscapeDataString("<20.5") + "&-out=" + Uri.EscapeDataString(string.Join(',', Columns)) + "&-out.max=400000";
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                var text = await Http.GetStringAsync(uri, ct);
                return Parse(text);
            }
            catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                Console.Error.WriteLine($"{e.GetType().Name} at {ra:F3} {dec:F3}, again in a moment");
                await Task.Delay(TimeSpan.FromSeconds(5 * (attempt + 1)), ct);
            }
        }
        return null;
    }

    // Comment lines, then one line of names, one of units, one of dashes, then the rows; nothing but comments where the cone is empty.
    private static List<Source> Parse(string text)
    {
        var lines = text.Split('\n').Select(static l => l.TrimEnd('\r')).Where(static l => l.Length > 0 && l[0] != '#').ToArray();
        var sources = new List<Source>();
        if (lines.Length < 4)
        {
            return sources;
        }
        var names = lines[0].Split('\t');
        var at = Columns.Select(c => Array.IndexOf(names, c)).ToArray();
        if (at.Contains(-1))
        {
            throw new InvalidDataException($"The answer lacks a column: {lines[0]}");
        }
        foreach (var fields in lines.Skip(3).Select(static l => l.Split('\t')).Where(f => f.Length >= names.Length))
        {
            var v = at.Select(i => N(fields[i])).ToArray();
            sources.Add(new Source(v[0], v[1], v[2], v[3] / v[4], Math.Sqrt((v[5] * v[5]) + (v[7] * v[7])) / Math.Sqrt((v[6] * v[6]) + (v[8] * v[8])), v[9], v[10], v[11]));
        }
        return sources;
    }

    private static double N(string field) => double.TryParse(field, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : double.NaN;

    private static void Report(List<(Galaxy Galaxy, int Rule, int Own, double Chance)> rows, int places, long bytes)
    {
        string F(double value) => value.ToString("F1", CultureInfo.InvariantCulture);
        Console.WriteLine($"{places} places, {bytes} bytes.\n\n| Rule | Galaxies | Sources | By chance |\n|---|---|---|---|");
        for (var rule = 0; rule < Rules.Length; rule++)
        {
            var by = rows.Where(r => r.Rule == rule).ToArray();
            Console.WriteLine($"| {Rules[rule].Name} | {by.Length} | {by.Sum(static r => r.Own)} | {F(by.Sum(static r => r.Chance))} |");
        }
        var none = rows.Where(static r => r.Rule < 0 && r.Own > 0).ToArray();
        Console.WriteLine($"| left out, too many by chance | {none.Length} | {none.Sum(static r => r.Own)} | {F(none.Sum(static r => r.Chance))} |\n\n| Galaxy | Size | Own | By chance |\n|---|---|---|---|");
        foreach (var (galaxy, _, own, chance) in rows.Where(static r => r.Rule >= 0).OrderByDescending(static r => r.Own).Take(20))
        {
            Console.WriteLine($"| {galaxy.Name} | {F(galaxy.Major)} x {F(galaxy.Minor)}' | {own} | {F(chance)} |");
        }
        Console.WriteLine("\nLeft out: " + string.Join(", ", none.OrderByDescending(static r => r.Own).Take(20).Select(r => $"{r.Galaxy.Name} ({r.Own}, {F(r.Chance)} by chance)")));
    }
}
