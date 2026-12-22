using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Dataset.Training;
using TianWen.Lib.IO;

namespace TrainingBoard;

/// <summary>
/// The board's index of the data roots: run logs, tile sources, teachers, packed masks and arms. Each root is walked a few
/// levels deep through <see cref="FileEnumeration"/> (never into a <c>tiles</c> folder, a code checkout or a junction), and a
/// file is read again only when its size or time moved. A fresh walk of DE1's rounds root on a cold disk took minutes, so
/// a walk publishes what it has found every two seconds; a warm one takes about a second, so the index walks again every
/// minute. Only <see cref="RefreshAsync"/> touches the bookkeeping below, and it runs on one task at a time.
/// </summary>
internal sealed partial class BoardIndex(ImmutableArray<BoardRoot> roots, TimeProvider time, ILogger<BoardIndex> logger)
{
    /// <summary>How deep a walk lists folders below a root: <c>rounds/r25/kt/cache-short-cc</c> is depth 3.</summary>
    public const int MaxDepth = 3;

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase) { "tiles", "__pycache__", ".git", "node_modules", "obj" };
    private static readonly string[] ReportExtensions = [".txt", ".log", ".png", ".md"];
    private const int MaxReportsPerArm = 400;
    private static readonly TimeSpan PublishEvery = TimeSpan.FromSeconds(2);

    private IndexSnapshot _snapshot = new(roots, [], [], [], [], [], new WalkStatus(false, 0, 0, null, null, null));

    // The refresh's own bookkeeping, carried from walk to walk so an unchanged file is not read again.
    private readonly Dictionary<string, (Stamp Stamp, bool IsRun)> _logProbes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RunEntry> _runs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Stamp Stamp, string? Line)> _statuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SourceEntry> _sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TeacherEntry> _teachers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, KeepEntry> _keeps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Stamp Row, Stamp Score, ArmRow? Parsed, ImmutableArray<ArmScoreLeaf> Leaves, bool StarScorecard)> _wholes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Stamp Stamp, ImmutableArray<string> Caches)> _commands = new(StringComparer.OrdinalIgnoreCase);

    // How many cells, and draws of each, a cache's goal is measured on when its meta.json does not settle it.
    private const int GoalCells = 8, GoalDraws = 2;

    public ImmutableArray<BoardRoot> Roots { get; } = roots;

    public IndexSnapshot Snapshot => Volatile.Read(ref _snapshot);

    /// <summary>One walk of every root, publishing as it goes and once at the end.</summary>
    public Task RefreshAsync(CancellationToken cancellationToken) => Task.Run(() => Walk(cancellationToken), cancellationToken);

    private void Walk(CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        var lastPublish = started;
        var found = new Found();
        var listed = 0;
        var probed = 0;
        foreach (var root in Roots)
        {
            if (root.Path is not { } rootPath || !Directory.Exists(rootPath))
            {
                continue;
            }
            var otherRoots = Roots.Where(r => r.Path is { } p && !string.Equals(p, rootPath, StringComparison.OrdinalIgnoreCase) && BoardRoots.IsUnder(rootPath, p))
                .Select(r => r.Path ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<(string Dir, int Depth, string? ReportOwner)>();
            stack.Push((rootPath, 0, null));
            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (dir, depth, owner) = stack.Pop();
                FileEntry[] entries;
                try
                {
                    entries = [.. FileEnumeration.EnumerateEntries(dir)];
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                listed++;
                // A code checkout (a worktree's .git is a file) holds sources and test logs, not data.
                if (depth > 0 && entries.Any(e => e.Name == ".git"))
                {
                    continue;
                }
                probed += Classify(root, rootPath, dir, depth, owner, entries, found);
                if (depth < MaxDepth)
                {
                    var name = Path.GetFileName(dir);
                    var childOwner = owner ?? (found.IsReportFolder(dir) ? dir : null);
                    foreach (var entry in entries)
                    {
                        if (entry.IsDirectory && !SkippedFolders.Contains(entry.Name) && !otherRoots.Contains(entry.Path))
                        {
                            // A report folder's own subfolders (heldout/, question/) hold its sheets; deeper ones are its tools'.
                            stack.Push((entry.Path, depth + 1, owner is null ? childOwner : null));
                        }
                    }
                }
                if (time.GetElapsedTime(lastPublish) >= PublishEvery)
                {
                    lastPublish = time.GetTimestamp();
                    Publish(found, new WalkStatus(true, listed, probed, Snapshot.Status.LastWalkEndedUtc, Snapshot.Status.LastWalkSeconds, dir));
                }
            }
        }
        Forget(found);
        var seconds = time.GetElapsedTime(started).TotalSeconds;
        Publish(found, new WalkStatus(false, listed, probed, time.GetUtcNow().UtcDateTime, seconds, null));
        logger.LogInformation("walked {Listed} folders in {Seconds:F1} s: {Logs} trainer logs, {Sources} tile sources, {Arms} arms",
            listed, seconds, Snapshot.Runs.Length, Snapshot.Sources.Length, Snapshot.Arms.Length);
    }

    /// <summary>What one walk found, by full path.</summary>
    private sealed class Found
    {
        public HashSet<string> Runs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Sources { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Teachers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Keeps { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Wholes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ScoreFolders { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<ReportFile>> Reports { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> RootKeyOf { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool IsReportFolder(string dir) => Wholes.Contains(dir) || ScoreFolders.Contains(dir);

        public void AddReport(string owner, ReportFile file)
        {
            if (!Reports.TryGetValue(owner, out var list))
            {
                Reports[owner] = list = [];
            }
            if (list.Count < MaxReportsPerArm)
            {
                list.Add(file);
            }
        }
    }

    // Reads what one folder's listing says; returns how many logs it had to open.
    private int Classify(BoardRoot root, string rootPath, string dir, int depth, string? reportOwner, FileEntry[] entries, Found found)
    {
        var files = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (!entry.IsDirectory)
            {
                files[entry.Name] = entry;
            }
        }
        var probed = 0;
        var relative = Path.GetRelativePath(rootPath, dir).Replace('\\', '/');
        var dirName = Path.GetFileName(dir);

        if (files.TryGetValue("meta.json", out var meta) && files.ContainsKey("tiles.f16"))
        {
            AddCache(root, dir, relative, meta, found);
        }
        if (files.TryGetValue(TileExportIndex.ManifestFileName, out var manifest))
        {
            AddExport(root, dir, relative, manifest, found);
        }
        if (files.TryGetValue("outputs.jsonl", out var outputs) && files.Keys.FirstOrDefault(n => EvalReport().IsMatch(n)) is { } report)
        {
            AddEval(root, dir, relative, outputs, files[report], found);
        }
        if (files.TryGetValue(TeacherOutputs.InfoFileName, out var teacherInfo) && files.ContainsKey(TeacherOutputs.FileName))
        {
            AddTeacher(dir, teacherInfo, found);
        }
        var isWhole = files.ContainsKey("row.txt") || files.ContainsKey("score.json");
        if (isWhole)
        {
            AddWhole(root, dir, files, found);
        }
        if (dirName.StartsWith("score-", StringComparison.OrdinalIgnoreCase) && depth > 0)
        {
            found.ScoreFolders.Add(dir);
            found.RootKeyOf[dir] = root.Key;
        }
        var owner = isWhole || found.ScoreFolders.Contains(dir) ? dir : reportOwner;

        foreach (var file in files.Values)
        {
            if (file.Name.EndsWith(PackedKeepMasks.Extension, StringComparison.OrdinalIgnoreCase) && files.TryGetValue(file.Name + ".json", out var side))
            {
                AddKeep(file, side, found);
            }
            if (owner is not null && ReportExtensions.Any(x => file.Name.EndsWith(x, StringComparison.OrdinalIgnoreCase)))
            {
                found.AddReport(owner, new ReportFile(file.Path, Path.GetRelativePath(owner, file.Path).Replace('\\', '/'),
                    file.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase), file.Length));
            }
            if (file.Name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            {
                probed += ProbeLog(root, rootPath, relative, file, files, found);
            }
        }
        return probed;
    }

    private int ProbeLog(BoardRoot root, string rootPath, string relative, FileEntry file, Dictionary<string, FileEntry> files, Found found)
    {
        var stamp = new Stamp(file.Length, file.LastWriteTimeUtc);
        var probed = 0;
        if (!_logProbes.TryGetValue(file.Path, out var probe) || probe.Stamp != stamp)
        {
            probe = (stamp, file.Length > 0 && TailHasStepLine(file.Path, file.Length));
            _logProbes[file.Path] = probe;
            probed = 1;
        }
        if (!probe.IsRun)
        {
            return probed;
        }
        found.Runs.Add(file.Path);
        var name = file.Name[..^".log".Length];
        var status = ReadStatus(files, name);
        if (!_runs.TryGetValue(file.Path, out var run))
        {
            run = new RunEntry(BoardIds.Of(file.Path), root.Key, file.Path, relative == "." ? "" : relative, name,
                new RunData(TrainerLogState.Empty, -1, default, status));
            _runs[file.Path] = run;
        }
        try
        {
            run.Refresh(status);
        }
        catch (IOException ex)
        {
            logger.LogDebug("{Log}: {Message}", file.Path, ex.Message);
        }
        run.CommandCaches = ReadCommandCaches(files, name);
        return probed;
    }

    // The caches a launcher's command file beside the log gives --cache: <name>.command.json, the trainer's ".train" left
    // off the name (r26k_s1.train.log beside r26k_s1.command.json).
    private ImmutableArray<string> ReadCommandCaches(Dictionary<string, FileEntry> files, string logName)
    {
        var stem = logName.EndsWith(".train", StringComparison.OrdinalIgnoreCase) ? logName[..^".train".Length] : logName;
        if (!files.TryGetValue(stem + ".command.json", out var command))
        {
            return [];
        }
        var stamp = new Stamp(command.Length, command.LastWriteTimeUtc);
        if (_commands.TryGetValue(command.Path, out var known) && known.Stamp == stamp)
        {
            return known.Caches;
        }
        ImmutableArray<string> caches = [];
        try
        {
            using var doc = JsonDocument.Parse(SharedRead.AllBytes(command.Path));
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                caches = TrainingGoals.CachesOfCommand([.. doc.RootElement.EnumerateArray().Select(a => a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : "")]);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            logger.LogDebug("{Command}: {Message}", command.Path, ex.Message);
        }
        _commands[command.Path] = (stamp, caches);
        return caches;
    }

    // The first line of <name>.status beside a run-r2.ps1 log (done, failed, stopped or what is running), or null.
    private string? ReadStatus(Dictionary<string, FileEntry> files, string logName)
    {
        if (!files.TryGetValue(logName + ".status", out var status))
        {
            return null;
        }
        var stamp = new Stamp(status.Length, status.LastWriteTimeUtc);
        if (_statuses.TryGetValue(status.Path, out var known) && known.Stamp == stamp)
        {
            return known.Line;
        }
        string? line = null;
        try
        {
            using var stream = new FileStream(status.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[Math.Min(512, (int)Math.Max(0, status.Length))];
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            line = System.Text.Encoding.UTF8.GetString(buffer, 0, read).Split('\r', '\n')[0].Trim();
        }
        catch (IOException)
        {
        }
        _statuses[status.Path] = (stamp, line);
        return line;
    }

    private static bool TailHasStepLine(string path, long length)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
            var take = (int)Math.Min(length, TrainerLog.RecogniseTailBytes);
            var buffer = new byte[take];
            stream.Seek(-take, SeekOrigin.End);
            var read = stream.ReadAtLeast(buffer, take, throwOnEndOfStream: false);
            return TrainerLog.HasStepLine(buffer.AsSpan(0, read));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void AddCache(BoardRoot root, string dir, string relative, FileEntry meta, Found found)
    {
        found.Sources.Add(dir);
        var stamp = new Stamp(meta.Length, meta.LastWriteTimeUtc);
        if (_sources.TryGetValue(dir, out var known) && known.Stamp == stamp)
        {
            return;
        }
        try
        {
            using var cache = TeacherCache.Open(dir, withTiles: false);
            var kind = cache.Injected ? (cache.Draws == 1 ? "draw" : "draws") : (cache.Draws == 1 ? "sub" : "subs");
            var detail = $"{cache.Slots} slots, {cache.Draws} {kind}, {cache.TrainCells:N0} train cells";
            // A cache records no background, only whether its draws were drawn (injected) or real subs.
            using var document = JsonDocument.Parse(SharedRead.AllBytes(meta.Path));
            var goal = CacheGoal(dir, document.RootElement, cache.Cells, cache.Slots, cache.Draws);
            _sources[dir] = new SourceEntry(BoardIds.Of(dir), SourceKind.Cache, root.Key, dir, relative, stamp, cache.Cells, cache.Channels, detail, null,
                goal, TrainingTruths.FromCache(cache.Injected, goal.Goal), CacheBake(document.RootElement));
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException or UnauthorizedAccessException)
        {
            _sources[dir] = new SourceEntry(BoardIds.Of(dir), SourceKind.Cache, root.Key, dir, relative, stamp, null, null, $"meta.json unreadable: {ex.Message}", null,
                TrainingGoalFinding.Unknown("its meta.json could not be read"), TruthFinding.NotRecorded, null);
        }
    }

    // A cache's goal: its meta.json where that settles it, else its first draws against the truth on cells spread over it.
    private TrainingGoalFinding CacheGoal(string dir, JsonElement meta, int cells, int slots, int draws)
    {
        if (TrainingGoals.FromCacheMeta(meta) is { } said)
        {
            return said;
        }
        if (cells == 0 || draws < 1 || slots < 2)
        {
            return TrainingGoalFinding.Unknown("meta.json does not say, and it has no draw to measure");
        }
        try
        {
            using var cache = TeacherCache.Open(dir);
            var tails = default(DifferenceTails);
            var picks = Math.Min(GoalCells, cells);
            for (var p = 0; p < picks; p++)
            {
                var cell = picks == 1 ? 0 : (int)((long)p * (cells - 1) / (picks - 1));
                var truth = cache.ReadSlot(cell, 0);
                for (var slot = 1; slot <= Math.Min(GoalDraws, draws) && slot < slots; slot++)
                {
                    tails += TrainingGoals.MeasureTails(cache.ReadSlot(cell, slot), truth);
                }
            }
            return TrainingGoals.FromTails(tails);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return TrainingGoalFinding.Unknown($"meta.json does not say, and its tiles could not be read: {ex.Message}");
        }
    }

    // An export's goal by its degradations.jsonl's first and last rows; a bake of real subs has none.
    private static TrainingGoalFinding ExportGoal(string dir)
    {
        var path = Path.Combine(dir, "degradations.jsonl");
        if (!File.Exists(path))
        {
            return TrainingGoalFinding.Unknown("no degradations.jsonl: a bake of subs and masters, which every goal starts from");
        }
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var take = (int)Math.Min(stream.Length, 64 * 1024);
            var head = new byte[take];
            stream.ReadAtLeast(head, take, throwOnEndOfStream: false);
            var firstEnd = head.AsSpan().IndexOf((byte)'\n');
            var first = TrainingGoals.ModeOfDegradationRow(firstEnd < 0 ? head : head.AsSpan(0, firstEnd));
            stream.Seek(-take, SeekOrigin.End);
            var tail = new byte[take];
            var read = stream.ReadAtLeast(tail, take, throwOnEndOfStream: false);
            var body = tail.AsSpan(0, read).TrimEnd("\r\n"u8);
            var lastStart = body.LastIndexOf((byte)'\n') + 1;
            var last = TrainingGoals.ModeOfDegradationRow(body[lastStart..]);
            return TrainingGoals.FromDegradationModes(first, last);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return TrainingGoalFinding.Unknown($"degradations.jsonl could not be read: {ex.Message}");
        }
    }

    // The bake a cache's cells were cut from: --prepare records the folder it read as "bake", an export's (whose degrade command
    // names the bake) or the bake itself. Null when it records none, or that folder is gone or outside the roots.
    private string? CacheBake(JsonElement meta)
        => meta.TryGetProperty("bake", out var bake) && bake.ValueKind == JsonValueKind.String && bake.GetString() is { Length: > 0 } folder
            && BoardRoots.Inside(Roots, folder) is { } inside && Directory.Exists(inside) ? ExportOrigin(inside).Bake : null;

    // What an export's truth is and which bake it was cut from, by the newest line of its degrade-commands.jsonl (read from the
    // file's tail, the file being a line per run); a folder with a manifest and no degradations.jsonl is a bake, whose frames
    // are the night's own.
    private static (TruthFinding Truth, string? Bake) ExportOrigin(string dir)
    {
        var path = Path.Combine(dir, TrainingTruths.DegradeCommandsFileName);
        if (!File.Exists(path))
        {
            var rows = Path.Combine(dir, "degradations.jsonl");
            return File.Exists(rows) ? (TrainingTruths.FromDegradationMode(FirstRowMode(rows)), null)
                : (new TruthFinding(TruthSky.Photo, DrawKind.RealSubs), dir);
        }
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var take = (int)Math.Min(stream.Length, 64 * 1024);
            stream.Seek(-take, SeekOrigin.End);
            var tail = new byte[take];
            var read = stream.ReadAtLeast(tail, take, throwOnEndOfStream: false);
            var newest = TrainingTruths.LastLine(tail.AsSpan(0, read));
            return (TrainingTruths.FromDegradeCommandLine(newest), TrainingTruths.BakeOfDegradeCommandLine(newest));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (TruthFinding.NotRecorded, null);
        }
    }

    // The Mode of a degradations.jsonl's first row, from the file's head.
    private static string? FirstRowMode(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[(int)Math.Min(stream.Length, 64 * 1024)];
            var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            var span = head.AsSpan(0, read);
            var end = span.IndexOf((byte)'\n');
            return TrainingGoals.ModeOfDegradationRow(end < 0 ? span : span[..end]);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void AddExport(BoardRoot root, string dir, string relative, FileEntry manifest, Found found)
    {
        found.Sources.Add(dir);
        var stamp = new Stamp(manifest.Length, manifest.LastWriteTimeUtc);
        if (_sources.TryGetValue(dir, out var known) && known.Stamp == stamp)
        {
            return;
        }
        // The cells are counted when the export is first opened: a bake's manifest is half a gigabyte.
        var (truth, bake) = ExportOrigin(dir);
        _sources[dir] = new SourceEntry(BoardIds.Of(dir), SourceKind.Export, root.Key, dir, relative, stamp, null, null,
            $"manifest {manifest.Length / 1048576.0:F1} MB", null, ExportGoal(dir), truth, bake);
    }

    private void AddEval(BoardRoot root, string dir, string relative, FileEntry outputs, FileEntry report, Found found)
    {
        found.Sources.Add(dir);
        var stamp = new Stamp(outputs.Length, outputs.LastWriteTimeUtc);
        if (_sources.TryGetValue(dir, out var known) && known.Stamp == stamp)
        {
            return;
        }
        string? exportRoot = null;
        int? cells = null;
        try
        {
            exportRoot = ReadExportRoot(report.Path);
            cells = CountLines(outputs.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("{Eval}: {Message}", dir, ex.Message);
        }
        // Its goal is its inputs' export's, read from the export's own degradations.jsonl when that lies inside a root.
        TrainingGoalFinding goal;
        if (exportRoot is null)
        {
            goal = TrainingGoalFinding.Unknown("its report names no export");
        }
        else if (BoardRoots.Inside(Roots, exportRoot) is not { } inside)
        {
            goal = TrainingGoalFinding.Unknown("its inputs' export lies outside the roots");
        }
        else
        {
            var exportGoal = ExportGoal(inside);
            goal = exportGoal.Goal == TrainingGoal.Unknown ? exportGoal : exportGoal with { Why = $"its inputs' export: {exportGoal.Why}" };
        }
        var (truth, bake) = exportRoot is not null && BoardRoots.Inside(Roots, exportRoot) is { } truthRoot && Directory.Exists(truthRoot)
            ? ExportOrigin(truthRoot) : (TruthFinding.NotRecorded, null);
        _sources[dir] = new SourceEntry(BoardIds.Of(dir), SourceKind.Eval, root.Key, dir, relative, stamp, cells, null,
            exportRoot is null ? "no export root in its report" : $"inputs from {exportRoot}", exportRoot, goal, truth, bake);
    }

    // A starless-eval report names its inputs' export first (ExportRoot); its first few KiB hold it, the rest is per star.
    private static string? ReadExportRoot(string reportPath)
    {
        using var stream = new FileStream(reportPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[8192];
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        var match = ExportRootProperty().Match(System.Text.Encoding.UTF8.GetString(buffer, 0, read));
        return match.Success ? JsonSerializer.Deserialize<string>("\"" + match.Groups["v"].Value + "\"") : null;
    }

    private static int CountLines(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        var buffer = new byte[1 << 16];
        var lines = 0;
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            lines += buffer.AsSpan(0, read).Count((byte)'\n');
        }
        return lines;
    }

    private void AddTeacher(string dir, FileEntry info, Found found)
    {
        found.Teachers.Add(dir);
        var stamp = new Stamp(info.Length, info.LastWriteTimeUtc);
        if (_teachers.TryGetValue(dir, out var known) && known.Stamp == stamp)
        {
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(SharedRead.AllBytes(info.Path));
            if (doc.RootElement.TryGetProperty("cache_meta_sha256", out var sha) && sha.GetString() is { } value)
            {
                _teachers[dir] = new TeacherEntry(dir, value, stamp);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            logger.LogDebug("{Teacher}: {Message}", dir, ex.Message);
        }
    }

    private void AddKeep(FileEntry file, FileEntry side, Found found)
    {
        found.Keeps.Add(file.Path);
        var stamp = new Stamp(side.Length, side.LastWriteTimeUtc);
        if (_keeps.TryGetValue(file.Path, out var known) && known.Stamp == stamp)
        {
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(SharedRead.AllBytes(side.Path));
            if (doc.RootElement.TryGetProperty("keys_sha256", out var sha) && sha.GetString() is { } value)
            {
                _keeps[file.Path] = new KeepEntry(file.Path, value, stamp);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            logger.LogDebug("{Keep}: {Message}", file.Path, ex.Message);
        }
    }

    private void AddWhole(BoardRoot root, string dir, Dictionary<string, FileEntry> files, Found found)
    {
        found.Wholes.Add(dir);
        found.RootKeyOf[dir] = root.Key;
        var rowStamp = files.TryGetValue("row.txt", out var row) ? new Stamp(row.Length, row.LastWriteTimeUtc) : default;
        var scoreStamp = files.TryGetValue("score.json", out var score) ? new Stamp(score.Length, score.LastWriteTimeUtc) : default;
        if (_wholes.TryGetValue(dir, out var known) && known.Row == rowStamp && known.Score == scoreStamp)
        {
            return;
        }
        ArmRow? parsed = null;
        ImmutableArray<ArmScoreLeaf> leaves = [];
        var starScorecard = false;
        try
        {
            if (row.Path is { } rowPath && SharedRead.FirstNonBlankLine(rowPath) is { } line)
            {
                parsed = ArmScores.ParseRow(line);
            }
            if (score.Path is { } scorePath)
            {
                using var doc = JsonDocument.Parse(SharedRead.AllBytes(scorePath));
                leaves = ArmScores.Flatten(doc.RootElement);
                starScorecard = TrainingGoals.IsStarRemovalScorecard(doc.RootElement);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            logger.LogDebug("{Whole}: {Message}", dir, ex.Message);
        }
        _wholes[dir] = (rowStamp, scoreStamp, parsed, leaves, starScorecard);
    }

    // Drops what the last walk found and this one did not: a deleted log, cache or arm leaves the board.
    private void Forget(Found found)
    {
        foreach (var gone in _runs.Keys.Where(k => !found.Runs.Contains(k)).ToArray())
        {
            _runs.Remove(gone);
        }
        foreach (var gone in _sources.Keys.Where(k => !found.Sources.Contains(k)).ToArray())
        {
            _sources.Remove(gone);
        }
        foreach (var gone in _teachers.Keys.Where(k => !found.Teachers.Contains(k)).ToArray())
        {
            _teachers.Remove(gone);
        }
        foreach (var gone in _keeps.Keys.Where(k => !found.Keeps.Contains(k)).ToArray())
        {
            _keeps.Remove(gone);
        }
        foreach (var gone in _wholes.Keys.Where(k => !found.Wholes.Contains(k)).ToArray())
        {
            _wholes.Remove(gone);
        }
        foreach (var gone in _commands.Keys.Where(k => !File.Exists(k)).ToArray())
        {
            _commands.Remove(gone);
        }
        foreach (var gone in _logProbes.Keys.Where(k => !File.Exists(k)).ToArray())
        {
            _logProbes.Remove(gone);
        }
    }

    // While a walk runs, the snapshot holds what the last walk found plus what this one has found so far.
    private void Publish(Found found, WalkStatus status)
    {
        var runs = _runs.Values.OrderBy(r => r.RootKey, StringComparer.Ordinal).ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToImmutableArray();
        var sources = _sources.Values.OrderBy(s => s.Kind).ThenBy(s => s.RootKey, StringComparer.Ordinal).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToImmutableArray();
        var arms = BuildArms(found, sources);
        Volatile.Write(ref _snapshot, new IndexSnapshot(Roots, runs, sources, arms, [.. _teachers.Values], [.. _keeps.Values], status));
    }

    private ImmutableArray<ArmEntry> BuildArms(Found found, ImmutableArray<SourceEntry> sources)
    {
        // Eval sets are named by the folder above on-random, on-twin-plain and the like.
        var evalsByName = sources.Where(s => s.Kind == SourceKind.Eval)
            .GroupBy(s => ArmScores.ArmName(EvalArmFolder(s.Folder)), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var scoreByName = found.ScoreFolders.GroupBy(f => ArmScores.ArmName(Path.GetFileName(f)), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var arms = new List<ArmEntry>();
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (dir, whole) in _wholes)
        {
            var name = ArmScores.ArmName(Path.GetFileName(dir));
            named.Add(name);
            arms.Add(Arm(dir, name, whole.Parsed, whole.Leaves, whole.StarScorecard));
        }
        foreach (var (name, folders) in scoreByName)
        {
            if (!named.Contains(name))
            {
                named.Add(name);
                arms.Add(Arm(folders[0], name, null, [], false));
            }
        }
        foreach (var (name, evals) in evalsByName)
        {
            if (!named.Contains(name))
            {
                arms.Add(Arm(EvalArmFolder(evals[0].Folder), name, null, [], false));
            }
        }
        return [.. arms.OrderBy(a => a.Set, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)];

        ArmEntry Arm(string folder, string name, ArmRow? row, ImmutableArray<ArmScoreLeaf> leaves, bool starScorecard)
        {
            var reports = new List<ReportFile>();
            if (found.Reports.TryGetValue(folder, out var own))
            {
                reports.AddRange(own);
            }
            foreach (var score in scoreByName.GetValueOrDefault(name) ?? [])
            {
                if (!string.Equals(score, folder, StringComparison.OrdinalIgnoreCase) && found.Reports.TryGetValue(score, out var more))
                {
                    reports.AddRange(more.Select(r => r with { Name = Path.GetFileName(score) + "/" + r.Name }));
                }
            }
            var rootKey = found.RootKeyOf.GetValueOrDefault(folder)
                ?? Roots.FirstOrDefault(r => r.Path is { } p && BoardRoots.IsUnder(p, folder))?.Key ?? "";
            return new ArmEntry(BoardIds.Of(folder), name, Path.GetFileName(Path.GetDirectoryName(folder) ?? "") ?? "", rootKey, folder, row, leaves,
                [.. reports], [.. (evalsByName.GetValueOrDefault(name) ?? []).Select(e => e.Id)], starScorecard);
        }
    }

    // An eval set's arm folder: the folder above on-random (r2i_synth4_s0/on-random), or the set's own.
    private static string EvalArmFolder(string evalDir)
        => Path.GetFileName(evalDir).StartsWith("on-", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(evalDir) is { } parent ? parent : evalDir;

    [GeneratedRegex(@"^starless-eval-v\d+\.json$", RegexOptions.IgnoreCase)]
    private static partial Regex EvalReport();

    [GeneratedRegex("\"ExportRoot\"\\s*:\\s*\"(?<v>(?:[^\"\\\\]|\\\\.)*)\"")]
    private static partial Regex ExportRootProperty();
}

/// <summary>Walks the index once at start and then every minute, for as long as the board runs.</summary>
internal sealed class IndexRefresher(BoardIndex index, OpenedSources opened, ILogger<IndexRefresher> logger) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Every);
        do
        {
            try
            {
                await index.RefreshAsync(stoppingToken);
                opened.Sweep(index.Snapshot);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "the index walk failed; the next one is in a minute");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
