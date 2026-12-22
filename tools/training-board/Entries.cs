using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using TianWen.Lib.Imaging.Dataset.Training;

namespace TrainingBoard;

/// <summary>Ids the page puts in its routes: twelve hex characters of the SHA-256 of a full path, upper case ignored.</summary>
internal static class BoardIds
{
    public static string Of(string path) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())))[..12];
}

/// <summary>What a run's log holds now: its parsed lines, the stamp they were read at, and its <c>.status</c> line.</summary>
internal sealed record RunData(TrainerLogState Log, long Length, DateTime LastWriteUtc, string? Status);

/// <summary>
/// A trainer log the index found by its step lines. Its data is replaced as the log grows, by the index's refresh or by a
/// request that finds the file changed, each publishing a new <see cref="RunData"/> with one compare-and-swap; a request
/// never waits on another.
/// </summary>
internal sealed class RunEntry(string id, string rootKey, string path, string folder, string name, RunData data)
{
    private RunData _data = data;

    /// <summary>The caches its launcher's <c>.command.json</c> beside the log gives <c>--cache</c>, as the walk last read
    /// them; replaced whole.</summary>
    public ImmutableArray<string> CommandCaches { get; set; } = [];

    public string Id { get; } = id;
    public string RootKey { get; } = rootKey;
    public string Path { get; } = path;
    public string Folder { get; } = folder;
    public string Name { get; } = name;

    public RunData Data => Volatile.Read(ref _data);

    /// <summary>The data with the lines written since it was read, when the file's size or time moved.</summary>
    public RunData Refresh(string? status)
    {
        var current = Data;
        var info = new FileInfo(Path);
        if (!info.Exists)
        {
            return current;
        }
        if (info.Length == current.Length && info.LastWriteTimeUtc == current.LastWriteUtc && status == current.Status)
        {
            return current;
        }
        var log = info.Length == current.Length && info.LastWriteTimeUtc == current.LastWriteUtc ? current.Log : TrainerLog.ReadMore(current.Log, Path);
        var next = new RunData(log, info.Length, info.LastWriteTimeUtc, status);
        var seen = Interlocked.CompareExchange(ref _data, next, current);
        return ReferenceEquals(seen, current) ? next : seen;
    }

    /// <summary><see cref="Refresh(string?)"/> keeping the status the index last read.</summary>
    public RunData Refresh() => Refresh(Data.Status);
}

/// <summary>One run of one log: the log and the run's segment in it.</summary>
internal readonly record struct RunPlace(RunEntry Run, int Segment);

/// <summary>
/// Which runs of the index's logs are runs of their own and which only copy another's lines (a chain's summary, a
/// launcher's last line, a watcher's copy, a log copied to another folder), by <see cref="TrainerLog.FindCopies"/>. A log
/// is listed when it holds a run of its own; each such run names the logs that copy it, and each copy the runs it copies.
/// </summary>
internal sealed class RunFold
{
    // Each log's runs as the fold weighs them, kept while that RunData is the log's.
    private static readonly ConditionalWeakTable<RunData, object> LinesByData = new();

    private readonly Dictionary<string, ImmutableArray<int>> _own = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Id, int Segment), List<RunPlace>> _copies = [];
    private readonly Dictionary<(string Id, int Segment), ImmutableArray<RunPlace>> _copyOf = [];

    private RunFold() { }

    /// <summary>How many logs hold a run of their own.</summary>
    public int Listed { get; private set; }

    /// <summary>The segments of <paramref name="run"/>'s log that are runs of their own, in order; empty when it only copies.</summary>
    public ImmutableArray<int> Own(RunEntry run) => _own.GetValueOrDefault(run.Id, []);

    /// <summary>The logs that copy the run at <paramref name="segment"/> of <paramref name="run"/>'s log.</summary>
    public ImmutableArray<RunPlace> CopiesOf(RunEntry run, int segment) => _copies.TryGetValue((run.Id, segment), out var copies) ? [.. copies] : [];

    /// <summary>The runs whose lines the run at <paramref name="segment"/> of <paramref name="run"/>'s log copies.</summary>
    public ImmutableArray<RunPlace> CopyOf(RunEntry run, int segment) => _copyOf.GetValueOrDefault((run.Id, segment), []);

    public static RunFold Of(ImmutableArray<RunEntry> runs, RunData[] data)
    {
        var lines = new List<TrainerRunLines>();
        var places = new List<RunPlace>();
        for (var i = 0; i < runs.Length; i++)
        {
            var path = runs[i].Path;
            var ofLog = (ImmutableArray<TrainerRunLines>)LinesByData.GetValue(data[i], d => TrainerLog.LinesOf(d.Log, path, d.LastWriteUtc));
            foreach (var run in ofLog)
            {
                lines.Add(run);
                places.Add(new RunPlace(runs[i], run.Segment));
            }
        }
        var copies = TrainerLog.FindCopies(lines);
        var fold = new RunFold();
        var own = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < lines.Count; i++)
        {
            var place = places[i];
            if (copies[i].IsEmpty)
            {
                (own.TryGetValue(place.Run.Id, out var segments) ? segments : own[place.Run.Id] = []).Add(place.Segment);
                continue;
            }
            fold._copyOf[(place.Run.Id, place.Segment)] = [.. copies[i].Select(h => places[h])];
            foreach (var holder in copies[i])
            {
                var key = (places[holder].Run.Id, places[holder].Segment);
                (fold._copies.TryGetValue(key, out var list) ? list : fold._copies[key] = []).Add(place);
            }
        }
        for (var i = 0; i < runs.Length; i++)
        {
            // A log with no line in any run yet has nothing to copy: it is listed as it is.
            ImmutableArray<int> segments = own.TryGetValue(runs[i].Id, out var found) ? [.. found] : data[i].Log.Segments == 0 ? [0] : [];
            fold._own[runs[i].Id] = segments;
            fold.Listed += segments.IsEmpty ? 0 : 1;
        }
        return fold;
    }
}

/// <summary>The kind of tile source.</summary>
internal enum SourceKind
{
    /// <summary>A trainer's prepared cache (<c>meta.json</c> + <c>tiles.f16</c>).</summary>
    Cache,

    /// <summary>A tile export (<c>tiles-manifest.jsonl</c>).</summary>
    Export,

    /// <summary>An eval set: a model's outputs beside its inputs (<c>outputs.jsonl</c> + <c>starless-eval-v*.json</c>).</summary>
    Eval,
}

/// <summary>A file as a listing stated it: enough to tell a changed one.</summary>
internal readonly record struct Stamp(long Length, DateTime LastWriteUtc);

/// <summary>
/// A tile source the index found: its folder and the file whose stamp says it changed (<c>meta.json</c>, the manifest,
/// <c>outputs.jsonl</c>), and what the index read of it cheaply (a cache's meta, an eval's export root, what its truth is).
/// </summary>
/// <param name="Bake">The bake its cells were cut from, as its own files name it (its cells' origins are pixels of that bake's
/// masters); itself for a bake; null where its files do not say.</param>
internal sealed record SourceEntry(
    string Id,
    SourceKind Kind,
    string RootKey,
    string Folder,
    string Name,
    Stamp Stamp,
    int? Cells,
    int? Channels,
    string? Detail,
    string? ExportRoot,
    TrainingGoalFinding Goal,
    TruthFinding Truth,
    string? Bake);

/// <summary>A teacher's outputs folder (<c>teacher.json</c> + <c>teacher.f16</c>) and the cache meta it was made over.</summary>
internal sealed record TeacherEntry(string Folder, string CacheMetaSha256, Stamp Stamp);

/// <summary>A packed mask file (<c>*.keep.u8</c> + its sidecar) and the cache keys it was packed for.</summary>
internal sealed record KeepEntry(string Path, string KeysSha256, Stamp Stamp);

/// <summary>A file an arm's folders hold that the page can show: a text report or a picture.</summary>
internal sealed record ReportFile(string Path, string Name, bool IsImage, long Length);

/// <summary>
/// A scored arm: one <c>score_whole.py</c> tag folder (<c>row.txt</c>, <c>score.json</c>), or, for a name with none, the arm
/// step's <c>score-&lt;name&gt;</c> folder or an eval set's folder. Reports and eval sets of the same name are joined to it.
/// </summary>
internal sealed record ArmEntry(
    string Id,
    string Name,
    string Set,
    string RootKey,
    string Folder,
    ArmRow? Row,
    ImmutableArray<ArmScoreLeaf> Leaves,
    ImmutableArray<ReportFile> Reports,
    ImmutableArray<string> EvalSourceIds,
    bool StarScorecard);

/// <summary>How the index's walk stands.</summary>
internal sealed record WalkStatus(bool Walking, int DirectoriesListed, int LogsProbed, DateTime? LastWalkEndedUtc, double? LastWalkSeconds, string? Current);

/// <summary>Everything the index knows, replaced whole: a request reads one snapshot and never sees half a walk.</summary>
internal sealed class IndexSnapshot(
    ImmutableArray<BoardRoot> roots,
    ImmutableArray<RunEntry> runs,
    ImmutableArray<SourceEntry> sources,
    ImmutableArray<ArmEntry> arms,
    ImmutableArray<TeacherEntry> teachers,
    ImmutableArray<KeepEntry> keeps,
    WalkStatus status)
{
    private readonly Dictionary<string, RunEntry> _runsById = runs.ToDictionary(r => r.Id, StringComparer.Ordinal);
    private readonly Dictionary<string, SourceEntry> _sourcesById = sources.ToDictionary(s => s.Id, StringComparer.Ordinal);
    private readonly Dictionary<string, ArmEntry> _armsById = arms.ToDictionary(a => a.Id, StringComparer.Ordinal);

    public ImmutableArray<BoardRoot> Roots { get; } = roots;
    public ImmutableArray<RunEntry> Runs { get; } = runs;
    public ImmutableArray<SourceEntry> Sources { get; } = sources;
    public ImmutableArray<ArmEntry> Arms { get; } = arms;
    public ImmutableArray<TeacherEntry> Teachers { get; } = teachers;
    public ImmutableArray<KeepEntry> Keeps { get; } = keeps;
    public WalkStatus Status { get; } = status;

    public RunEntry? Run(string id) => _runsById.GetValueOrDefault(id);

    // The goals of the caches and exports by full path, for a run's log naming them.
    private Dictionary<string, TrainingGoalFinding>? _cacheGoals, _exportGoals;

    private static string? PathKey(string path)
    {
        // A path printed on an Azure node (/mnt/...) names no folder here; it is not made into one on this drive.
        if (!Path.IsPathFullyQualified(path))
        {
            return null;
        }
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private Dictionary<string, TrainingGoalFinding> GoalsOf(SourceKind kind) => Sources.Where(s => s.Kind == kind)
        .GroupBy(s => Path.TrimEndingDirectorySeparator(s.Folder), StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.First().Goal, StringComparer.OrdinalIgnoreCase);

    // Built once per snapshot; two requests may both build it, and either copy is the same.
    private Dictionary<string, TrainingGoalFinding> GoalsOnce(ref Dictionary<string, TrainingGoalFinding>? field, SourceKind kind)
    {
        if (Volatile.Read(ref field) is { } known)
        {
            return known;
        }
        var built = GoalsOf(kind);
        return Interlocked.CompareExchange(ref field, built, null) ?? built;
    }

    /// <summary>A run's goal from what its log names and its command file (<see cref="TrainingGoals.ForRun"/>).</summary>
    public TrainingGoalFinding GoalOf(RunEntry run, RunData data)
    {
        var caches = GoalsOnce(ref _cacheGoals, SourceKind.Cache);
        var exports = GoalsOnce(ref _exportGoals, SourceKind.Export);
        return TrainingGoals.ForRun(data.Log.Facts, run.CommandCaches,
            path => PathKey(path) is { } key && caches.TryGetValue(key, out var goal) ? goal : null,
            path => PathKey(path) is { } key && exports.TryGetValue(key, out var goal) ? goal : null);
    }

    /// <summary>
    /// An arm's goal: score_whole.py's scorecard is a star remover's; else what its eval sets' exports agree on; else the
    /// goal of the run of its name (its log, or its log with the trainer's ".train").
    /// </summary>
    public TrainingGoalFinding GoalOf(ArmEntry arm)
    {
        if (arm.StarScorecard)
        {
            return new TrainingGoalFinding(TrainingGoal.StarRemoval, "score.json is score_whole.py's star-removal scorecard");
        }
        var evals = arm.EvalSourceIds.Select(Source).OfType<SourceEntry>().Select(e => e.Goal).ToList();
        if (evals.Any(e => e.Goal != TrainingGoal.Unknown))
        {
            return TrainingGoals.Agreeing(evals, "its eval sets");
        }
        var runs = Runs.Where(r => IsRunOf(r, arm)).Select(r => GoalOf(r, r.Data)).ToList();
        return runs.Count > 0 ? TrainingGoals.Agreeing(runs, "the run of its name") : TrainingGoalFinding.Unknown("no scorecard, eval set or run of its name says");
    }

    /// <summary>The arms that score <paramref name="run"/>: those of its name, the one rule <see cref="GoalOf(ArmEntry)"/> joins them by.</summary>
    public ImmutableArray<ArmEntry> ArmsOf(RunEntry run) => [.. Arms.Where(a => IsRunOf(run, a))];

    /// <summary>A run and an arm are one model's when the run's log is named as the arm, or as the arm with the trainer's ".train".</summary>
    private static bool IsRunOf(RunEntry run, ArmEntry arm)
        => string.Equals(run.Name, arm.Name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(run.Name, arm.Name + ".train", StringComparison.OrdinalIgnoreCase);

    // The fold of the runs as their data stood when it was worked out; worked out again once any log's data has moved.
    private sealed record FoldOf(RunData[] Data, RunFold Fold);

    private FoldOf? _fold;

    /// <summary>Which runs are copies of others, for the runs' data as it is now.</summary>
    public RunFold Fold()
    {
        var data = new RunData[Runs.Length];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = Runs[i].Data;
        }
        if (Volatile.Read(ref _fold) is { } cached && cached.Data.Length == data.Length)
        {
            var same = true;
            for (var i = 0; same && i < data.Length; i++)
            {
                same = ReferenceEquals(cached.Data[i], data[i]);
            }
            if (same)
            {
                return cached.Fold;
            }
        }
        // Two requests may both work it out; either answer is the fold of what they read.
        var fold = RunFold.Of(Runs, data);
        Volatile.Write(ref _fold, new FoldOf(data, fold));
        return fold;
    }
    public SourceEntry? Source(string id) => _sourcesById.GetValueOrDefault(id);
    public ArmEntry? Arm(string id) => _armsById.GetValueOrDefault(id);
}
