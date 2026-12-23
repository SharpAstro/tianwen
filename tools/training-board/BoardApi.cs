using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SharpAstro.Png;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Dataset.Training;

namespace TrainingBoard;

// What crosses the wire. A number that is not finite (a held-out of nan, a best of inf) crosses as null, never as 0.

internal sealed record RootDto(string Key, string? Path, bool Present, string? WhyAbsent);

internal sealed record StatusDto(ImmutableArray<RootDto> Roots, bool Walking, int DirectoriesListed, int LogsProbed, DateTimeOffset? LastWalkEnded,
    double? LastWalkSeconds, string? Current, int Runs, int Sources, int Arms, DateTimeOffset Now);

internal sealed record RunDto(string Id, string Name, string Folder, string Root, string Path, string State, bool Finished, string? Status,
    int? Step, int? Steps, double? Loss, double? BestHeldOut, int? BestHeldOutStep, double? TilesPerSecond, double? ElapsedMinutes,
    double? MinutesLeft, DateTimeOffset LastWrite, int Segments, ImmutableArray<string> Terms, string Goal, string GoalWhy);

internal sealed record StepDto(int Step, int Steps, double? Loss, double? Rate, double? Elapsed, int Segment, Dictionary<string, double?> Terms);

internal sealed record HeldOutDto(int Step, double? HeldOut, double? Window, double? Best, int BestStep, string Rate, string Note, int Segment);

internal sealed record RunLinkDto(string Id, string Name, string Folder, string Root, int Segment, int Segments);

internal sealed record SegmentLinksDto(int Segment, ImmutableArray<RunLinkDto> Copies, ImmutableArray<RunLinkDto> CopyOf);

internal sealed record RunDetailDto(RunDto Run, ImmutableArray<StepDto> Steps, ImmutableArray<HeldOutDto> HeldOut, int After, int HeldAfter,
    int LogSegments, ImmutableArray<int> Segments, ImmutableArray<SegmentLinksDto> Links, ImmutableArray<ArmDto> Arms);

/// <param name="Made">When the file that dates it (a cache's meta.json, an export's manifest, an eval's outputs) was last written.</param>
/// <param name="Truth">What its truth is: photo, plate (the photo less its stars), synthetic, or not-recorded.</param>
/// <param name="TruthWords">The same in words for the page, with its draws.</param>
/// <param name="TruthBadge">The truth's badge (<see cref="TruthFinding.SkyBadge"/>) and whether it is the synthetic kind.</param>
/// <param name="Plates">How many plates (sessions) it was cut from, or null where its files do not say (<see cref="SourcePlates"/>).</param>
/// <param name="PlateObjects">Those plates' objects, most plates first.</param>
/// <param name="PlatesPending">Its plates are still being read; ask again.</param>
internal sealed record SourceDto(string Id, string Kind, string Root, string Name, string Folder, int? Cells, int? Channels, string? Detail,
    string Goal, string GoalWhy, DateTimeOffset Made, string Truth, string TruthWords, string TruthBadge, bool TruthSynthetic, string DrawBadge,
    int? Plates, ImmutableArray<string> PlateObjects, bool PlatesPending);

internal sealed record CellDto(int Index, string Session, int X, int Y, string? Label);

internal sealed record CellsDto(int Total, int Skip, ImmutableArray<CellDto> Cells, string? ThumbLeft, string? ThumbRight);

internal sealed record FrameDto(string Id, string Label, string Group, int Channels, int Width, int Height, string Display);

internal sealed record CellDetailDto(CellDto Cell, ImmutableArray<FrameDto> Frames);

internal sealed record FieldDto(string Values, double? Sort, string Text);

internal sealed record ArmDto(string Id, string Name, string Set, string Root, string Folder, string? Tag, Dictionary<string, FieldDto> Fields,
    Dictionary<string, object?> Leaves, int Reports, int Evals, string Goal, string GoalWhy);

internal sealed record ArmsDto(ImmutableArray<string> Labels, ImmutableArray<string> LeafNames, ImmutableArray<ArmDto> Arms);

internal sealed record ReportDto(int Index, string Name, bool Image, long Size);

internal sealed record EvalDto(string Id, string Name, int? Cells, string? Detail);

internal sealed record ArmDetailDto(ArmDto Arm, ImmutableArray<ReportDto> Reports, ImmutableArray<EvalDto> Evals);

internal sealed record ErrorDto(string Error);

/// <summary>The board's endpoints: each reads one index snapshot and answers from it.</summary>
internal static class BoardApi
{
    private const int MaxTake = 500;
    private const int ReportTailBytes = 256 * 1024;
    private const int ThumbSide = 128;

    private static double? Finite(double value) => double.IsFinite(value) ? value : null;

    // A goal as the page's filter knows it.
    internal static string GoalId(TrainingGoal goal) => goal switch
    {
        TrainingGoal.StarRemoval => "star-removal",
        TrainingGoal.Denoise => "denoise",
        TrainingGoal.Deconvolution => "deconvolution",
        _ => "unknown",
    };

    private static double? Finite(double? value) => value is { } v && double.IsFinite(v) ? v : null;

    internal static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    public static StatusDto Status(IndexSnapshot snapshot, TimeProvider time)
    {
        var walk = snapshot.Status;
        return new StatusDto(
            [.. snapshot.Roots.Select(r => new RootDto(r.Key, r.Path, r.Present, r.WhyAbsent))],
            walk.Walking, walk.DirectoriesListed, walk.LogsProbed, walk.LastWalkEndedUtc is { } ended ? Utc(ended) : null, walk.LastWalkSeconds,
            walk.Current, snapshot.Fold().Listed, snapshot.Sources.Length, snapshot.Arms.Length, time.GetUtcNow());
    }

    // A log's row: the last of its runs of its own, and how many it holds.
    private static RunDto ToDto(IndexSnapshot snapshot, RunEntry run, RunData data, TimeProvider time, int segment, int ownRuns)
    {
        var goal = snapshot.GoalOf(run, data);
        var summary = TrainerLog.Summarise(data.Log, segment, data.LastWriteUtc, time.GetUtcNow().UtcDateTime, data.Status);
        var last = summary.Last;
        return new RunDto(run.Id, run.Name, run.Folder, run.RootKey, run.Path, summary.State == TrainerRunState.Live ? "live" : "ended", summary.Finished,
            data.Status, last?.Step, last?.Steps, last is { } l ? Finite(l.Loss) : null, Finite(summary.BestHeldOut), summary.BestHeldOutStep,
            last is { } r ? Finite(r.TilesPerSecond) : null, last is { } e ? Finite(e.ElapsedMinutes) : null, Finite(summary.MinutesLeft),
            Utc(data.LastWriteUtc), ownRuns, last is { } t ? [.. t.Terms.Select(x => x.Name)] : [], GoalId(goal.Goal), goal.Why);
    }

    /// <summary>Every log that holds a run of its own, live first; a log that only copies others' lines is not listed.</summary>
    public static ImmutableArray<RunDto> Runs(IndexSnapshot snapshot, TimeProvider time)
    {
        var fold = snapshot.Fold();
        return [.. snapshot.Runs.Select(r => (Run: r, Data: r.Data, Own: fold.Own(r)))
            .Where(r => !r.Own.IsEmpty)
            .Select(r => ToDto(snapshot, r.Run, r.Data, time, r.Own[^1], r.Own.Length))
            .OrderBy(r => r.State == "live" ? 0 : 1)
            .ThenByDescending(r => r.LastWrite)];
    }

    private static RunLinkDto LinkOf(RunPlace place)
        => new(place.Run.Id, place.Run.Name, place.Run.Folder, place.Run.RootKey, place.Segment, place.Run.Data.Log.Segments);

    public static IResult Run(IndexSnapshot snapshot, string id, int after, int heldAfter, TimeProvider time)
    {
        if (snapshot.Run(id) is not { } run)
        {
            return Results.NotFound(new ErrorDto($"no run {id}"));
        }
        RunData data;
        try
        {
            data = run.Refresh();
        }
        catch (IOException)
        {
            // The log is being replaced: what was read before is still the run's.
            data = run.Data;
        }
        var log = data.Log;
        // A log read again from its start (it shrank) has fewer lines than the page holds: it starts over.
        if (after > log.Steps.Length || heldAfter > log.HeldOut.Length)
        {
            after = 0;
            heldAfter = 0;
        }
        var steps = log.Steps.Skip(Math.Max(0, after)).Select(s => new StepDto(s.Step, s.Steps, Finite(s.Loss), Finite(s.TilesPerSecond), Finite(s.ElapsedMinutes),
            s.Segment, s.Terms.GroupBy(t => t.Name).ToDictionary(g => g.Key, g => Finite(g.Last().Value))));
        var held = log.HeldOut.Skip(Math.Max(0, heldAfter)).Select(h => new HeldOutDto(h.Step, Finite(h.HeldOut), Finite(h.Window), Finite(h.Best), h.BestStep,
            h.Rate, h.Note, h.Segment));
        // The log's runs of their own; a log that only copies (reached by a link) offers all its runs, each naming its source.
        var fold = snapshot.Fold();
        var own = fold.Own(run);
        ImmutableArray<int> offered = own.IsEmpty ? [.. Enumerable.Range(0, Math.Max(1, log.Segments))] : own;
        var links = offered.Select(segment => new SegmentLinksDto(segment, [.. fold.CopiesOf(run, segment).Select(LinkOf)],
            [.. fold.CopyOf(run, segment).Select(LinkOf)]));
        // Where its scores are: the arms of its name (a score step's folder, a full step's row), which the Arms view lists.
        var arms = snapshot.ArmsOf(run).Select(a => ToDto(snapshot, a));
        return Results.Ok(new RunDetailDto(ToDto(snapshot, run, data, time, offered[^1], own.Length), [.. steps], [.. held], log.Steps.Length, log.HeldOut.Length,
            log.Segments, offered, [.. links], [.. arms]));
    }

    public static ImmutableArray<SourceDto> Sources(IndexSnapshot snapshot, OpenedSources opened, SourcePlates sourcePlates)
        => [.. snapshot.Sources.Select(s =>
        {
            var plates = sourcePlates.Of(s);
            return new SourceDto(s.Id, s.Kind.ToString().ToLowerInvariant(), s.RootKey, s.Name, s.Folder,
                s.Cells ?? opened.KnownCells(s.Id), s.Channels, s.Detail, GoalId(s.Goal.Goal), s.Goal.Why ?? "", Utc(s.Stamp.LastWriteUtc),
                TruthId(s.Truth.Sky), TruthWords(s.Truth), s.Truth.SkyBadge, s.Truth.SkyIsSynthetic, s.Truth.DrawBadge, plates.Count, plates.Objects,
                plates.Pending);
        })];

    /// <summary>A truth's id on the wire: photo, plate, synthetic or not-recorded.</summary>
    public static string TruthId(TruthSky sky) => sky switch
    {
        TruthSky.Photo => "photo",
        TruthSky.StarlessPlate => "plate",
        TruthSky.SyntheticSky => "synthetic",
        _ => "not-recorded",
    };

    // "starless plate of the photo; draws: drawn stars on the truth (synthetic)", the draws' words without their number.
    private static string TruthWords(TruthFinding truth)
    {
        var draws = truth.DrawLabel(1);
        var colon = draws.IndexOf(": ", StringComparison.Ordinal);
        var drawWords = truth.Draws switch
        {
            DrawKind.NotRecorded => null,
            DrawKind.RealSubs => "real subs",
            _ => colon < 0 ? null : draws[(colon + 2)..],
        };
        return drawWords is null ? truth.SkyWords : $"{truth.SkyWords}; draws: {drawWords}";
    }

    private static IResult? TryOpen(IndexSnapshot snapshot, OpenedSources opened, string id, out OpenedSource? source)
    {
        source = null;
        if (snapshot.Source(id) is not { } entry)
        {
            return Results.NotFound(new ErrorDto($"no tile source {id}"));
        }
        try
        {
            source = opened.Open(entry, snapshot);
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or KeyNotFoundException)
        {
            return Results.Json(new ErrorDto($"{entry.Folder} could not be read: {ex.Message}"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static CellDto ToDto(CellInfo cell) => new(cell.Index, cell.Session, cell.X, cell.Y, cell.Label);

    public static IResult Cells(IndexSnapshot snapshot, OpenedSources opened, string id, int skip, int take)
    {
        if (TryOpen(snapshot, opened, id, out var source) is { } failed)
        {
            return failed;
        }
        var open = source ?? throw new InvalidOperationException("an open source");
        skip = Math.Clamp(skip, 0, open.CellCount);
        take = Math.Clamp(take, 0, MaxTake);
        var cells = Enumerable.Range(skip, Math.Min(take, open.CellCount - skip)).Select(i => ToDto(open.Cell(i)));
        var pair = open.CellCount > 0 ? open.ThumbFrames(0) : new ThumbPair(null, null, "", "");
        return Results.Ok(new CellsDto(open.CellCount, skip, [.. cells], pair.LeftLabel, pair.RightLabel));
    }

    /// <summary>The id of the photo frame the board cuts from a bake (<see cref="SessionPhotos"/>).</summary>
    public const string BakePhotoFrame = "photo";

    public static IResult Cell(IndexSnapshot snapshot, OpenedSources opened, SessionPhotos photos, string id, int cell)
    {
        if (TryOpen(snapshot, opened, id, out var source) is { } failed)
        {
            return failed;
        }
        var open = source ?? throw new InvalidOperationException("an open source");
        if ((uint)cell >= (uint)open.CellCount)
        {
            return Results.NotFound(new ErrorDto($"no cell {cell} of {open.CellCount}"));
        }
        var info = open.Cell(cell);
        return Results.Ok(new CellDetailDto(ToDto(info), [.. WithPhotoFirst(snapshot, photos, snapshot.Source(id), info, open.Frames(cell)).Select(f =>
            new FrameDto(f.Id, f.Label, f.Group, f.Channels, f.Width, f.Height, f.Display.ToString().ToLowerInvariant()))]));
    }

    /// <summary>
    /// A cell's frames with the photo first, so it is the page's first choice beside the truth: the photo the source wrote,
    /// else the session's master from a bake (<see cref="BakePhotoFrame"/>), else none.
    /// </summary>
    internal static IEnumerable<FrameInfo> WithPhotoFirst(IndexSnapshot snapshot, SessionPhotos photos, SourceEntry? source, CellInfo cell,
        ImmutableArray<FrameInfo> frames)
    {
        var written = frames.Where(f => f.Id.EndsWith("-photo", StringComparison.Ordinal)).ToArray();
        if (written.Length == 0 && frames.FirstOrDefault(f => f.Group == "frames") is { } first && photos.Find(snapshot, source, cell.Session) is { } master)
        {
            written = [new FrameInfo(BakePhotoFrame, FrameLabels.PhotoFromBake(master, photos.BlackPointOf(source)), "frames", first.Channels, first.Width, first.Height, FrameDisplay.Image)];
        }
        return written.Concat(frames.Where(f => !f.Id.EndsWith("-photo", StringComparison.Ordinal)));
    }

    /// <summary>The cell's photo cut from a bake's master (<see cref="SessionPhotos"/>); the same read cuts the source's
    /// nearby cells of the session too.</summary>
    public static async Task<IResult> PhotoAsync(IndexSnapshot snapshot, OpenedSources opened, SessionPhotos photos, string id, int cell,
        CancellationToken cancellationToken)
    {
        if (TryOpen(snapshot, opened, id, out var source) is { } failed)
        {
            return failed;
        }
        var open = source ?? throw new InvalidOperationException("an open source");
        if ((uint)cell >= (uint)open.CellCount || snapshot.Source(id) is not { } entry)
        {
            return Results.NotFound(new ErrorDto($"no cell {cell} of {open.CellCount}"));
        }
        var info = open.Cell(cell);
        if (photos.Find(snapshot, entry, info.Session) is not { } master || open.Frames(cell).FirstOrDefault(f => f.Group == "frames") is not { } first)
        {
            return Results.NotFound(new ErrorDto($"no bake the board indexes holds the stacked master of {info.Session}"));
        }
        // The source's other cells of the session, nearest first, are cut by the same read.
        var near = new List<(int X, int Y)>();
        for (var step = 1; step <= 400 && near.Count < 96; step++)
        {
            foreach (var other in new[] { cell - step, cell + step })
            {
                if ((uint)other < (uint)open.CellCount && open.Cell(other) is { } o && o.Session == info.Session)
                {
                    near.Add((o.X, o.Y));
                }
            }
        }
        try
        {
            return await photos.CutAsync(master, photos.BlackPointOf(entry), info.X, info.Y, first.Width, near, cancellationToken) is { } tile
                ? new TileResult(tile)
                : Results.Json(new ErrorDto($"{master.Path} could not be read as a FITS image"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Results.Json(new ErrorDto($"{master.Path} could not be read: {ex.Message}"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>
    /// The cell's whole plate, small (<see cref="SessionPhotos.PlateAsync"/>), as a PNG, with the cell's square on it in the
    /// plate's pixels (<c>X-Plate-Box</c>: x, y, side) and what it is (<c>X-Plate-Label</c>); 404 where no bake the board
    /// indexes holds the session's master.
    /// </summary>
    public static async Task<IResult> PlateAsync(IndexSnapshot snapshot, OpenedSources opened, SessionPhotos photos, string id, int cell,
        CancellationToken cancellationToken)
    {
        if (TryOpen(snapshot, opened, id, out var source) is { } failed)
        {
            return failed;
        }
        var open = source ?? throw new InvalidOperationException("an open source");
        if ((uint)cell >= (uint)open.CellCount || snapshot.Source(id) is not { } entry)
        {
            return Results.NotFound(new ErrorDto($"no cell {cell} of {open.CellCount}"));
        }
        var info = open.Cell(cell);
        if (photos.Find(snapshot, entry, info.Session) is not { } master)
        {
            return Results.NotFound(new ErrorDto($"no bake the board indexes holds the stacked master of {info.Session}"));
        }
        var side = open.Frames(cell).FirstOrDefault(f => f.Group == "frames")?.Width ?? 256;
        try
        {
            return await photos.PlateAsync(master, photos.BlackPointOf(entry), cancellationToken) is { } plate
                ? new PlateResult(plate, info.X, info.Y, side, FrameLabels.PlateFromBake(master, photos.BlackPointOf(entry)))
                : Results.Json(new ErrorDto($"{master.Path} could not be read as a FITS image"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Results.Json(new ErrorDto($"{master.Path} could not be read: {ex.Message}"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    public static IResult Tile(IndexSnapshot snapshot, OpenedSources opened, string id, int cell, string frame)
    {
        if (TryOpen(snapshot, opened, id, out var source) is { } failed)
        {
            return failed;
        }
        var open = source ?? throw new InvalidOperationException("an open source");
        if ((uint)cell >= (uint)open.CellCount)
        {
            return Results.NotFound(new ErrorDto($"no cell {cell} of {open.CellCount}"));
        }
        try
        {
            return open.Read(cell, frame) is { } tile ? new TileResult(tile) : Results.NotFound(new ErrorDto($"cell {cell} has no frame {frame}"));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            return Results.Json(new ErrorDto($"cell {cell} frame {frame} could not be read: {ex.Message}"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    public static IResult Thumb(IndexSnapshot snapshot, OpenedSources opened, string id, string cellName)
    {
        var digits = cellName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? cellName[..^4] : cellName;
        if (!int.TryParse(digits, out var cell))
        {
            return Results.NotFound(new ErrorDto($"no cell {cellName}"));
        }
        if (TryOpen(snapshot, opened, id, out var source) is { } failed)
        {
            return failed;
        }
        var open = source ?? throw new InvalidOperationException("an open source");
        if ((uint)cell >= (uint)open.CellCount)
        {
            return Results.NotFound(new ErrorDto($"no cell {cell} of {open.CellCount}"));
        }
        try
        {
            var pair = open.ThumbFrames(cell);
            if (open.Read(cell, pair.Right) is not { } right)
            {
                return Results.NotFound(new ErrorDto($"cell {cell} has no frame to show"));
            }
            var left = pair.Left is { } l ? open.Read(cell, l) : null;
            return Results.File(Thumbnail(left, right), "image/png");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            return Results.Json(new ErrorDto($"cell {cell} could not be read: {ex.Message}"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>
    /// A cell's thumbnail, 128 by 128, each pixel the mean of its block (2 by 2 for a 256 tile), clipped to [0, 1]: one
    /// channel is grey, three are colour. With a left frame of the same size, the left half is that frame's middle half of
    /// columns and the right half the same columns of <paramref name="right"/>, both on the one scale, so what differs
    /// between them is what the draw adds; with none, <paramref name="right"/> whole.
    /// </summary>
    public static byte[] Thumbnail(TileData? left, TileData right)
    {
        var block = Math.Max(1, right.Width / ThumbSide);
        var width = right.Width / block;
        var height = right.Height / block;
        var split = left is { } l && l.Width == right.Width && l.Height == right.Height;
        var rgb = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                // Split: thumbnail column x of a half shows source columns from a quarter of the tile in.
                var (tile, sourceX) = !split ? (right, x) : x < width / 2 ? (left ?? right, x + width / 4) : (right, x - width / 4);
                for (var c = 0; c < 3; c++)
                {
                    rgb[(y * width + x) * 3 + c] = BlockByte(tile, c, sourceX * block, y * block, block);
                }
            }
        }
        return PngWriter.EncodeRgb8(rgb, width, height);
    }

    // The mean of a block of one channel (grey for a one-channel tile), clipped to [0, 1], as a byte.
    private static byte BlockByte(TileData tile, int c, int x0, int y0, int block)
    {
        var plane = tile.Width * tile.Height;
        var channel = tile.Channels >= 3 ? c : 0;
        var sum = 0f;
        for (var dy = 0; dy < block; dy++)
        {
            var row = channel * plane + (y0 + dy) * tile.Width + x0;
            for (var dx = 0; dx < block; dx++)
            {
                sum += tile.Values[row + dx];
            }
        }
        var mean = sum / (block * block);
        return (byte)Math.Round(Math.Clamp(float.IsFinite(mean) ? mean : 0f, 0f, 1f) * 255f);
    }

    private static ArmDto ToDto(IndexSnapshot snapshot, ArmEntry arm) => ToDto(arm, snapshot.GoalOf(arm));

    private static ArmDto ToDto(ArmEntry arm, TrainingGoalFinding goal) => new(arm.Id, arm.Name, arm.Set, arm.RootKey, arm.Folder, arm.Row?.Tag,
        arm.Row is { } row ? row.Fields.GroupBy(f => f.Label).ToDictionary(g => g.Key, g => new FieldDto(g.First().Values, Finite(g.First().SortValue), g.First().Text)) : [],
        arm.Leaves.GroupBy(l => l.Name).ToDictionary(g => g.Key, g => g.First() is { Number: { } n } ? (object?)Finite(n) : g.First().Text),
        arm.Reports.Length, arm.EvalSourceIds.Length, GoalId(goal.Goal), goal.Why);

    public static ArmsDto Arms(IndexSnapshot snapshot)
    {
        var labels = new List<string>();
        var leafNames = new List<string>();
        var seenLabels = new HashSet<string>(StringComparer.Ordinal);
        var seenLeaves = new HashSet<string>(StringComparer.Ordinal);
        foreach (var arm in snapshot.Arms)
        {
            foreach (var field in arm.Row?.Fields ?? [])
            {
                if (seenLabels.Add(field.Label))
                {
                    labels.Add(field.Label);
                }
            }
            foreach (var leaf in arm.Leaves)
            {
                if (seenLeaves.Add(leaf.Name))
                {
                    leafNames.Add(leaf.Name);
                }
            }
        }
        return new ArmsDto([.. labels], [.. leafNames], [.. snapshot.Arms.Select(a => ToDto(snapshot, a))]);
    }

    public static IResult Arm(IndexSnapshot snapshot, string id)
    {
        if (snapshot.Arm(id) is not { } arm)
        {
            return Results.NotFound(new ErrorDto($"no arm {id}"));
        }
        var reports = arm.Reports.Select((r, i) => new ReportDto(i, r.Name, r.IsImage, r.Length));
        var evals = arm.EvalSourceIds.Select(snapshot.Source).OfType<SourceEntry>()
            .Select(e => new EvalDto(e.Id, Path.GetFileName(e.Folder), e.Cells, e.Detail));
        return Results.Ok(new ArmDetailDto(ToDto(snapshot, arm), [.. reports], [.. evals]));
    }

    public static IResult Report(IndexSnapshot snapshot, string id, int index)
    {
        if (snapshot.Arm(id) is not { } arm || (uint)index >= (uint)arm.Reports.Length)
        {
            return Results.NotFound(new ErrorDto($"no report {index} of arm {id}"));
        }
        var report = arm.Reports[index];
        if (BoardRoots.Inside(snapshot.Roots, report.Path) is not { } path)
        {
            return Results.NotFound(new ErrorDto("that report is outside the roots"));
        }
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (report.IsImage)
            {
                var image = new byte[stream.Length];
                stream.ReadExactly(image);
                return Results.File(image, "image/png");
            }
            // A long log: its end, where the answer is.
            var take = (int)Math.Min(stream.Length, ReportTailBytes);
            stream.Seek(-take, SeekOrigin.End);
            var bytes = new byte[take];
            stream.ReadExactly(bytes);
            var text = Encoding.UTF8.GetString(bytes);
            if (take < stream.Length)
            {
                text = $"(the last {take / 1024} KiB of {stream.Length / 1024} KiB)\n" + text[(text.IndexOf('\n') + 1)..];
            }
            return Results.Text(text, "text/plain; charset=utf-8");
        }
        catch (IOException ex)
        {
            return Results.Json(new ErrorDto($"{report.Name} could not be read: {ex.Message}"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}

/// <summary>A plate thumbnail as a PNG, the cell's square on it and its label in headers (ASCII: a bake's folder name is).</summary>
internal sealed class PlateResult(PlateThumb plate, int cellX, int cellY, int cellSide, string label) : IResult
{
    public async Task ExecuteAsync(HttpContext httpContext)
    {
        var response = httpContext.Response;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        response.ContentType = "image/png";
        response.Headers["X-Plate-Box"] = string.Create(inv, $"{cellX * plate.Scale:F1},{cellY * plate.Scale:F1},{cellSide * plate.Scale:F1}");
        response.Headers["X-Plate-Size"] = string.Create(inv, $"{plate.Width},{plate.Height},{plate.MasterWidth},{plate.MasterHeight}");
        response.Headers["X-Plate-Label"] = new string([.. label.Select(c => c is >= ' ' and <= '~' ? c : '?')]);
        response.Headers.CacheControl = "no-cache";
        response.ContentLength = plate.Png.Length;
        await response.Body.WriteAsync(plate.Png, httpContext.RequestAborted);
    }
}

/// <summary>A tile as little-endian float32, <c>[channel, row, column]</c>, its shape in headers.</summary>
internal sealed class TileResult(TileData tile) : IResult
{
    public async Task ExecuteAsync(HttpContext httpContext)
    {
        var response = httpContext.Response;
        response.ContentType = "application/octet-stream";
        response.Headers["X-Tile-Channels"] = tile.Channels.ToString(System.Globalization.CultureInfo.InvariantCulture);
        response.Headers["X-Tile-Width"] = tile.Width.ToString(System.Globalization.CultureInfo.InvariantCulture);
        response.Headers["X-Tile-Height"] = tile.Height.ToString(System.Globalization.CultureInfo.InvariantCulture);
        response.Headers.CacheControl = "no-cache";
        var bytes = MemoryMarshal.AsBytes(tile.Values.AsSpan()).ToArray();
        if (!BitConverter.IsLittleEndian)
        {
            throw new PlatformNotSupportedException("the board serves little-endian float32 and runs on a little-endian machine");
        }
        response.ContentLength = bytes.Length;
        await response.Body.WriteAsync(bytes, httpContext.RequestAborted);
    }
}
