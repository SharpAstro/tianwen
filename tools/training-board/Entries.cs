using System.Collections.Immutable;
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
/// <c>outputs.jsonl</c>), and what the index read of it cheaply (a cache's meta, an eval's export root).
/// </summary>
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
    string? ExportRoot);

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
    ImmutableArray<string> EvalSourceIds);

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
    public SourceEntry? Source(string id) => _sourcesById.GetValueOrDefault(id);
    public ArmEntry? Arm(string id) => _armsById.GetValueOrDefault(id);
}
