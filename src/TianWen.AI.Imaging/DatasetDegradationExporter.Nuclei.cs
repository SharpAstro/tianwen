using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.AI.Imaging;

/// <summary>
/// A list of galaxy nuclei (<see cref="GalaxyNuclei"/>, #1658), one per line as
/// <c>session id TAB name TAB x TAB y TAB peak sigma TAB extended share</c> with '#' comment lines: what
/// <c>tianwen dataset galaxy-nuclei</c> writes and the degrade export's <c>--keep-nuclei</c> reads. A session id holds '|'
/// and spaces, never a tab. The list is the record of which nuclei a training export kept, and a person may strike a line.
/// </summary>
public static class GalaxyNucleusList
{
    /// <summary>Reads a list into its nuclei by session, in the file's order.</summary>
    public static Dictionary<string, ImmutableArray<GalaxyNuclei.Nucleus>> Read(string path)
    {
        var bySession = new Dictionary<string, ImmutableArray<GalaxyNuclei.Nucleus>.Builder>(StringComparer.Ordinal);
        var number = 0;
        foreach (var line in File.ReadLines(path))
        {
            number++;
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }
            var parts = line.Split('\t');
            if (parts.Length != 6
                || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var x)
                || !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y)
                || !double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var sigma)
                || !double.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var share))
            {
                throw new FormatException($"{path}:{number}: expected 'session<TAB>name<TAB>x<TAB>y<TAB>peak sigma<TAB>extended share', got '{line}'");
            }
            if (!bySession.TryGetValue(parts[0], out var nuclei))
            {
                bySession[parts[0]] = nuclei = ImmutableArray.CreateBuilder<GalaxyNuclei.Nucleus>();
            }
            nuclei.Add(new GalaxyNuclei.Nucleus(parts[1], x, y, sigma, share));
        }
        return bySession.ToDictionary(static p => p.Key, static p => p.Value.ToImmutable(), StringComparer.Ordinal);
    }

    /// <summary>Writes a list, a header of comment lines first.</summary>
    public static void Write(string path, IEnumerable<string> header, IEnumerable<(string SessionId, GalaxyNuclei.Nucleus Nucleus)> rows)
    {
        var lines = header.Select(static h => "# " + h)
            .Concat(rows.Select(static r => string.Create(CultureInfo.InvariantCulture,
                $"{r.SessionId}\t{r.Nucleus.Name}\t{r.Nucleus.X}\t{r.Nucleus.Y}\t{r.Nucleus.PeakSigma:F1}\t{r.Nucleus.ExtendedShare:F3}")));
        File.WriteAllLines(path, lines);
    }
}

/// <summary>
/// R14: a list of catalogued galaxies' extents (<see cref="GalaxyNuclei.Ellipse"/>), one per line as
/// <c>session id TAB name TAB x TAB y TAB semi-major px TAB semi-minor px TAB angle deg TAB shaped</c> with '#' comment lines:
/// what <c>tianwen dataset galaxy-nuclei --ellipses-out</c> writes and a trainer's teacher mask reads
/// (training/star-removal/teacher_masks.py), in each master's frame pixels.
/// </summary>
public static class GalaxyEllipseList
{
    /// <summary>Reads a list into its ellipses by session, in the file's order.</summary>
    public static Dictionary<string, ImmutableArray<GalaxyNuclei.Ellipse>> Read(string path)
    {
        var bySession = new Dictionary<string, ImmutableArray<GalaxyNuclei.Ellipse>.Builder>(StringComparer.Ordinal);
        var number = 0;
        foreach (var line in File.ReadLines(path))
        {
            number++;
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }
            var parts = line.Split('\t');
            if (parts.Length != 8
                || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                || !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
                || !double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var a)
                || !double.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var b)
                || !double.TryParse(parts[6], NumberStyles.Float, CultureInfo.InvariantCulture, out var angleDeg)
                || !bool.TryParse(parts[7], out var shaped))
            {
                throw new FormatException($"{path}:{number}: expected 'session<TAB>name<TAB>x<TAB>y<TAB>semi-major<TAB>semi-minor<TAB>angle deg<TAB>shaped', got '{line}'");
            }
            if (!bySession.TryGetValue(parts[0], out var ellipses))
            {
                bySession[parts[0]] = ellipses = ImmutableArray.CreateBuilder<GalaxyNuclei.Ellipse>();
            }
            ellipses.Add(new GalaxyNuclei.Ellipse(parts[1], x, y, a, b, double.DegreesToRadians(angleDeg), shaped));
        }
        return bySession.ToDictionary(static p => p.Key, static p => p.Value.ToImmutable(), StringComparer.Ordinal);
    }

    /// <summary>Writes a list, a header of comment lines first.</summary>
    public static void Write(string path, IEnumerable<string> header, IEnumerable<(string SessionId, GalaxyNuclei.Ellipse Ellipse)> rows)
    {
        var lines = header.Select(static h => "# " + h)
            .Concat(rows.Select(static r => string.Create(CultureInfo.InvariantCulture,
                $"{r.SessionId}\t{r.Ellipse.Name}\t{r.Ellipse.X:F2}\t{r.Ellipse.Y:F2}\t{r.Ellipse.SemiMajorPx:F2}\t{r.Ellipse.SemiMinorPx:F2}\t{double.RadiansToDegrees(r.Ellipse.AngleRad):F2}\t{(r.Ellipse.Shaped ? "true" : "false")}")));
        File.WriteAllLines(path, lines);
    }
}

public static partial class DatasetDegradationExporter
{
    /// <summary>A listed nucleus and the bake's cells that hold it at least the margin inside their edge.</summary>
    public sealed record NucleusRow(string SessionId, GalaxyNuclei.Nucleus Nucleus, ImmutableArray<(int X, int Y)> Cells);

    /// <summary>What <see cref="ListGalaxyNucleiAsync"/> read: the nuclei, the sessions it looked at and how many of them
    /// had no plate solution (no WCS with a CD matrix in the master's header), which it cannot place a catalogue on, and the
    /// extent of every catalogued galaxy that reaches each solved master, nucleus or not, centred on it or up to
    /// <see cref="GalaxyNuclei.MaxSemiMajorPx"/> off it (<see cref="GalaxyNuclei.EllipsesInFrame"/>, R14).</summary>
    public sealed record NucleusListing(ImmutableArray<NucleusRow> Nuclei, int Sessions, ImmutableArray<string> Unsolved,
        ImmutableArray<(string SessionId, GalaxyNuclei.Ellipse Ellipse)> Ellipses);

    /// <summary>
    /// #1658: the catalogued galaxies' nuclei on each of a bake's retained masters (<see cref="GalaxyNuclei.InFrame"/> through
    /// the master's own WCS, then <see cref="GalaxyNuclei.Measure"/> at the field FWHM its plate's profile records), and for
    /// each the bake's cells that hold it at least <paramref name="marginPx"/> inside their edge: the nuclei list a degrade
    /// export's <c>--keep-nuclei</c> reads, and the cells its <c>--extra-cells</c> and a trainer's prepare add.
    /// </summary>
    public static async Task<NucleusListing> ListGalaxyNucleiAsync(
        string bakeRoot,
        string platesRoot,
        ICelestialObjectDB db,
        ImmutableArray<string> sessionFilters,
        double minPeakSigma = GalaxyNuclei.DefaultMinPeakSigma,
        int marginPx = GalaxyNuclei.DefaultCellMarginPx,
        ILogger? logger = null,
        CancellationToken cancellationToken = default,
        Action<string>? say = null)
    {
        SessionFilter.Require(sessionFilters);
        var cellsBySession = await ReadCellsAsync(Path.Combine(bakeRoot, DatasetTileExporter.ManifestFileName), cancellationToken);
        var sessions = SessionFilter.SelectAndAnnounce("galaxy-nuclei",
            [.. cellsBySession.Keys.OrderBy(static s => s, StringComparer.Ordinal)], sessionFilters, logger, say);
        var platesDir = Path.Combine(platesRoot, "plates");
        var rows = ImmutableArray.CreateBuilder<NucleusRow>();
        var unsolved = ImmutableArray.CreateBuilder<string>();
        var ellipses = ImmutableArray.CreateBuilder<(string SessionId, GalaxyNuclei.Ellipse Ellipse)>();
        foreach (var sessionId in sessions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var masterPath = RetainedMasterStore.PathFor(bakeRoot, sessionId);
            if (!File.Exists(masterPath))
            {
                logger?.LogWarning("[galaxy-nuclei] {Session}: no retained master, skipped", sessionId);
                continue;
            }
            // A session with no plate (a meridian flip's half, left out of a store) is one no Stars export takes either.
            if (await StarlessFieldProfile.ReadAsync(StarlessFieldProfile.PathFor(platesDir, DatasetTileExporter.Sanitize(sessionId)), cancellationToken) is not { } field)
            {
                logger?.LogWarning("[galaxy-nuclei] {Session}: the plates store has no field profile, skipped", sessionId);
                say?.Invoke($"[galaxy-nuclei] no field profile in the plates store, not read: {sessionId}");
                continue;
            }
            if (!Image.TryReadFitsFile(masterPath, out var master, out var wcs))
            {
                throw new IOException($"retained master for {sessionId} could not be read");
            }
            try
            {
                if (wcs is not { HasCDMatrix: true } solution)
                {
                    unsolved.Add(sessionId);
                    continue;
                }
                // The extents come first: a large galaxy centred off the frame covers part of it though no galaxy is centred on it.
                foreach (var ellipse in GalaxyNuclei.EllipsesInFrame(db, solution, master.Width, master.Height))
                {
                    ellipses.Add((sessionId, ellipse));
                }
                var candidates = GalaxyNuclei.InFrame(db, solution, master.Width, master.Height).ToList();
                if (candidates.Count == 0)
                {
                    continue;
                }
                var lum = GalaxyNuclei.Luminance(master);
                var sigma = GalaxyNuclei.PixelSigma(lum, master.Width, master.Height);
                var nuclei = GalaxyNuclei.Measure(lum, master.Width, master.Height, sigma, field.Luminance.Fwhm, candidates, minPeakSigma);
                var cells = cellsBySession[sessionId];
                foreach (var nucleus in nuclei)
                {
                    var holding = cells
                        .Where(c => nucleus.X >= c.X + marginPx && nucleus.X < c.X + c.TileSize - marginPx
                            && nucleus.Y >= c.Y + marginPx && nucleus.Y < c.Y + c.TileSize - marginPx)
                        .Select(static c => (c.X, c.Y))
                        .OrderBy(static c => c.Y).ThenBy(static c => c.X)
                        .ToImmutableArray();
                    rows.Add(new NucleusRow(sessionId, nucleus, holding));
                }
                logger?.LogInformation("[galaxy-nuclei] {Session}: {Candidates} catalogued galaxies on the frame, {Nuclei} nuclei at {Min} sigma or more",
                    sessionId, candidates.Count, nuclei.Length, minPeakSigma);
            }
            finally
            {
                master.Release();
            }
        }
        return new NucleusListing(rows.ToImmutable(), sessions.Count, unsolved.ToImmutable(), ellipses.ToImmutable());
    }

    /// <summary>
    /// Why <paramref name="options"/> cannot keep nuclei, or null when it can or does not ask to: a nucleus is put into a
    /// synthetic background's cells or a real pair's plate, the two backgrounds a star remover is trained on, and nowhere
    /// else.
    /// </summary>
    public static string? KeepNucleiRefusal(Options options)
        => options.KeepNucleiPath is null || (options.Mode == DegradationMode.Stars && (options.SyntheticBackground || options.RealPairs))
            ? null
            : "kept nuclei go into a Stars-mode export's synthetic background or a real pair's plate; give --background synthetic or real";

    /// <summary>
    /// The light each listed nucleus of a session is put back with: measured against the master on its unit scale, less
    /// <paramref name="truthPlanes"/> (a synthetic background's coarse part) or, when null, less <paramref name="unitTruth"/>
    /// (a real pair's plate). Logs each nucleus with its radius.
    /// </summary>
    private static ImmutableArray<GalaxyNuclei.Profile> NucleusProfiles(
        string sessionId, ImmutableArray<GalaxyNuclei.Nucleus> nuclei, Image master, float divisor, Image? unitTruth,
        IReadOnlyList<ReadOnlyMemory<float>>? truthPlanes, ILogger? logger)
    {
        if (nuclei.IsDefaultOrEmpty)
        {
            return [];
        }
        var unitMaster = DatasetTileExporter.ToUnitRange(master, divisor);
        try
        {
            var sigma = GalaxyNuclei.PixelSigma(GalaxyNuclei.Luminance(unitMaster), unitMaster.Width, unitMaster.Height);
            foreach (var nucleus in nuclei)
            {
                if (nucleus.X < 0 || nucleus.Y < 0 || nucleus.X >= master.Width || nucleus.Y >= master.Height)
                {
                    throw new InvalidOperationException($"{sessionId}: listed nucleus {nucleus.Name} at x{nucleus.X} y{nucleus.Y} is off its {master.Width} by {master.Height} master");
                }
            }
            // The brightest first, each against the truth with the ones before it put back: a pair's shared light goes back once.
            var measured = GalaxyNuclei.MeasureProfiles(nuclei, (nucleus, done) => truthPlanes is not null
                ? GalaxyNuclei.MeasureProfile(unitMaster, truthPlanes, nucleus.X, nucleus.Y, sigma, done)
                : GalaxyNuclei.MeasureProfile(unitMaster, unitTruth ?? throw new ArgumentNullException(nameof(unitTruth)), nucleus.X, nucleus.Y, sigma, done));
            logger?.LogInformation("[degrade] {Session}: {Count} galaxy nuclei kept in the truth ({Nuclei})", sessionId, measured.Length,
                string.Join(", ", measured.Select(static m => string.Create(CultureInfo.InvariantCulture, $"{m.Nucleus.Name} at x{m.Nucleus.X} y{m.Nucleus.Y} to {m.Profile.RadiusPx} px"))));
            return [.. measured.Select(static m => m.Profile)];
        }
        finally
        {
            if (!ReferenceEquals(unitMaster, master))
            {
                unitMaster.Release();
            }
        }
    }
}
