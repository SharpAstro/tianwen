using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.AI.Imaging;

/// <summary>
/// #2739: the census of an export's drawn bright stars (<c>tianwen dataset draw-census</c>). It reads <c>injections.jsonl</c>
/// (<see cref="DatasetDegradationExporter.InjectedStarRow.TopPx"/>, <see cref="DatasetDegradationExporter.InjectedStarRow.ListedV"/>,
/// the spikes with their line count, <see cref="DatasetDegradationExporter.InjectedStarRow.Giant"/> and the burnt-core mark
/// <see cref="DatasetDegradationExporter.InjectedStarRow.BesideBurnt"/>) and, for each draw, its catalogue planes' nebula channel at the
/// star's centre, and counts the saturated stars, the giants and the burnt-core stars by top size, by listed V, by spikes and
/// inside an emission-nebula plane. Every number is a count of rows; nothing is estimated.
/// </summary>
public static class DatasetDrawCensus
{
    /// <summary>The lower edges, pixels, of the top-size classes: under 4, 4 to 6, 6 to 8, 8 to 12, 12 to 18, 18 and over.</summary>
    public static readonly ImmutableArray<double> TopEdges = [4, 6, 8, 12, 18];

    /// <summary>The lower edges of the listed-V classes after "unlisted": under 1, 1 to 3, 3 to 5, 5 to 8, 8 and over.</summary>
    public static readonly ImmutableArray<double> VEdges = [1, 3, 5, 8];

    public static readonly ImmutableArray<string> TopLabels = ["under 4", "4 to 6", "6 to 8", "8 to 12", "12 to 18", "18 and over"];

    public static readonly ImmutableArray<string> VLabels = ["unlisted", "under 1", "1 to 3", "3 to 5", "5 to 8", "8 and over"];

    public static readonly ImmutableArray<string> SpikeLabels = ["none", "four-vane", "iris"];

    /// <summary>What one group of stars adds up to: its size, and its counts by top size (<see cref="TopLabels"/>, then a last
    /// "not recorded" for a row with no TopPx), by listed V (<see cref="VLabels"/>), by spikes (<see cref="SpikeLabels"/>) and the
    /// number standing inside an emission-nebula plane.</summary>
    public sealed record Tally(int Total, ImmutableArray<int> ByTop, ImmutableArray<int> ByListedV, ImmutableArray<int> BySpikes, int InNebula)
    {
        public static Tally Empty { get; } = new(0, Zeros(TopLabels.Length + 1), Zeros(VLabels.Length), Zeros(SpikeLabels.Length), 0);
    }

    /// <summary>One session's (or the whole export's) three groups: every saturated star (giants and burnt-core stars among them),
    /// the giants, and the stars drawn beside a burnt core; with the draws counted, and the draws that hold a burnt core.</summary>
    public sealed record SessionCensus(string SessionId, int Draws, int BurntCoreDraws, Tally Saturated, Tally Giants, Tally BurntCoreStars);

    public sealed record Report(string ExportDir, ImmutableArray<SessionCensus> Sessions, SessionCensus Total);

    /// <summary>The nebula plane's value at or over which a star stands in an emission-nebula plane: an emission nebula's
    /// <see cref="CataloguePlanes.NebulaValue"/> (0.5), less fp16's rounding.</summary>
    public const double EmissionFloor = 0.49;

    /// <summary>The nebula plane's value over which it is no longer an emission nebula (a reflection nebula is 1).</summary>
    public const double EmissionCeiling = 0.51;

    public static int TopClass(double? topPx)
    {
        if (topPx is not { } top || !double.IsFinite(top))
        {
            return TopLabels.Length;
        }
        var i = 0;
        while (i < TopEdges.Length && top >= TopEdges[i])
        {
            i++;
        }
        return i;
    }

    public static int ListedVClass(double? v)
    {
        if (v is not { } value || !double.IsFinite(value))
        {
            return 0;
        }
        var i = 1;
        foreach (var edge in VEdges)
        {
            if (value >= edge)
            {
                i++;
            }
        }
        return i;
    }

    public static int SpikeClass(DatasetDegradationExporter.SpikesRow? spikes)
        => spikes is null || spikes.Lines <= 0 ? 0 : spikes.Lines <= StarSpikeDraw.Lines ? 1 : 2;

    /// <summary>Counts <paramref name="exportDir"/>'s draws; a session filter keeps the sessions whose id contains any of
    /// <paramref name="sessionFilters"/> (case-insensitive).</summary>
    public static async Task<Report> RunAsync(string exportDir, IReadOnlyList<string>? sessionFilters = null, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(exportDir, DatasetDegradationExporter.InjectionManifestFileName);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"{exportDir} holds no {DatasetDegradationExporter.InjectionManifestFileName}", path);
        }
        var perSession = new SortedDictionary<string, Acc>(StringComparer.Ordinal);
        var total = new Acc("(all)");
        await foreach (var line in File.ReadLinesAsync(path, cancellationToken))
        {
            if (line.Length == 0)
            {
                continue;
            }
            DatasetDegradationExporter.InjectionRow? row;
            try
            {
                row = JsonSerializer.Deserialize(line, DatasetDegradationJsonContext.Default.InjectionRow);
            }
            catch (JsonException)
            {
                continue;
            }
            if (row is null || (sessionFilters is { Count: > 0 } && !sessionFilters.Any(f => row.SessionId.Contains(f, StringComparison.OrdinalIgnoreCase))))
            {
                continue;
            }
            if (!perSession.TryGetValue(row.SessionId, out var acc))
            {
                perSession[row.SessionId] = acc = new Acc(row.SessionId);
            }
            var nebula = ReadNebulaPlane(exportDir, row.Tile);
            foreach (var target in new[] { acc, total })
            {
                target.Draws++;
                if (row.Burnt is not null)
                {
                    target.BurntDraws++;
                }
            }
            foreach (var star in row.Stars)
            {
                if (!star.Saturated)
                {
                    continue;
                }
                var inNebula = nebula is { } plane && InEmission(plane, star.X, star.Y);
                foreach (var target in new[] { acc, total })
                {
                    target.Saturated.Add(star, inNebula);
                    if (star.Giant)
                    {
                        target.Giants.Add(star, inNebula);
                    }
                    if (star.BesideBurnt)
                    {
                        target.Burnt.Add(star, inNebula);
                    }
                }
            }
        }
        return new Report(exportDir, [.. perSession.Values.Select(static a => a.ToCensus())], total.ToCensus());
    }

    /// <summary>The nebula channel of the draw at <paramref name="tile"/>, or null where it has no catalogue planes.</summary>
    private static (float[] Values, int Size)? ReadNebulaPlane(string exportDir, string tile)
    {
        var planesPath = DatasetDegradationExporter.CataloguePathFor(Path.Combine(exportDir, tile.Replace('/', Path.DirectorySeparatorChar)));
        if (!File.Exists(planesPath))
        {
            return null;
        }
        var bytes = File.ReadAllBytes(planesPath);
        var size = (int)Math.Round(Math.Sqrt(bytes.Length / (2.0 * CataloguePlanes.Channels)));
        if ((long)CataloguePlanes.Channels * size * size * 2 != bytes.Length)
        {
            throw new InvalidDataException($"{planesPath} is {bytes.Length} bytes, not {CataloguePlanes.Channels} square fp16 planes");
        }
        var halfs = MemoryMarshal.Cast<byte, Half>(bytes.AsSpan());
        var plane = halfs.Slice(CataloguePlanes.NebulaeChannel * size * size, size * size);
        var values = new float[size * size];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = (float)plane[i];
        }
        return (values, size);
    }

    private static bool InEmission((float[] Values, int Size) plane, double x, double y)
    {
        var ix = (int)Math.Round(x);
        var iy = (int)Math.Round(y);
        if (ix < 0 || iy < 0 || ix >= plane.Size || iy >= plane.Size)
        {
            return false;
        }
        var v = plane.Values[(iy * plane.Size) + ix];
        return v >= EmissionFloor && v < EmissionCeiling;
    }

    private static ImmutableArray<int> Zeros(int n) => [.. new int[n]];

    private sealed class Acc(string sessionId)
    {
        public int Draws, BurntDraws;
        public readonly Group Saturated = new(), Giants = new(), Burnt = new();

        public SessionCensus ToCensus() => new(sessionId, Draws, BurntDraws, Saturated.ToTally(), Giants.ToTally(), Burnt.ToTally());
    }

    private sealed class Group
    {
        private int _total, _nebula;
        private readonly int[] _top = new int[TopLabels.Length + 1], _v = new int[VLabels.Length], _spikes = new int[SpikeLabels.Length];

        public void Add(DatasetDegradationExporter.InjectedStarRow star, bool inNebula)
        {
            _total++;
            _top[TopClass(star.TopPx)]++;
            _v[ListedVClass(star.ListedV)]++;
            _spikes[SpikeClass(star.Spikes)]++;
            if (inNebula)
            {
                _nebula++;
            }
        }

        public Tally ToTally() => new(_total, [.. _top], [.. _v], [.. _spikes], _nebula);
    }

    /// <summary>The report as text, per session and in total; each group on rows of its own.</summary>
    public static string Format(Report report)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"draw census of {report.ExportDir}");
        foreach (var s in report.Sessions.Append(report.Total))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{s.SessionId}: {s.Draws} draws, {s.BurntCoreDraws} with a burnt core");
            AppendGroup(sb, "saturated stars", s.Saturated);
            AppendGroup(sb, "giants", s.Giants);
            AppendGroup(sb, "burnt-core stars", s.BurntCoreStars);
        }
        return sb.ToString();
    }

    private static void AppendGroup(StringBuilder sb, string name, Tally t)
    {
        sb.AppendLine(CultureInfo.InvariantCulture, $"  {name}: {t.Total}, in an emission-nebula plane {t.InNebula}");
        sb.AppendLine("    top px:  " + Join([.. TopLabels, "not recorded"], t.ByTop));
        sb.AppendLine("    listed V: " + Join(VLabels, t.ByListedV));
        sb.AppendLine("    spikes:  " + Join(SpikeLabels, t.BySpikes));
    }

    private static string Join(IEnumerable<string> labels, ImmutableArray<int> counts)
        => string.Join(", ", labels.Zip(counts, static (l, c) => $"{l} {c}"));

    /// <summary>The report as indented JSON.</summary>
    public static string ToJson(Report report) => JsonSerializer.Serialize(report, DatasetDrawCensusJsonContext.Default.Report);
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(DatasetDrawCensus.Report))]
internal sealed partial class DatasetDrawCensusJsonContext : JsonSerializerContext;
