using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.IO.Enumeration;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Dataset;

/// <summary>
/// Scans archive roots for raw light frames and groups them into <see cref="ImagingSession"/>s.
/// All gating is header-based (frame type, exposure range, INSTRUME, provenance) with a
/// path-segment exclusion as belt-and-braces for processed-data directories whose frames still
/// carry Light-like headers; duplicates (same camera + DATE-OBS + exposure + dimensions) are
/// kept once, first archive root winning, so callers pass the canonical root first.
/// </summary>
public static class SessionDiscovery
{
    /// <summary>Directory names that hold frames of one type inside a session
    /// (…/&lt;session&gt;/LIGHT/…). The parent of the shallowest such component is the session
    /// directory; such a directory sitting directly under an archive root is a shared
    /// calibration library, not a session.</summary>
    private static readonly ImmutableHashSet<string> FrameDirNames = ImmutableHashSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "light", "lights", "dark", "darks", "bias", "biases",
        "flat", "flats", "darkflat", "darkflats", "rawframes");

    /// <summary>Per-gate drop counters: reported by the CLI so exclusions are never silent.</summary>
    public sealed record DiscoveryStats(
        int Scanned,
        int NotLight,
        int ExposureOutOfRange,
        int InstrumentExcluded,
        int SoftwareExcluded,
        int ObjectExcluded,
        int PathExcluded,
        /// <summary>Frames with no session directory under the root they were reported under. NOT an
        /// exclusion the caller asked for: on a library-shaped archive it means the root is one level
        /// too HIGH, since a top-level <c>lights</c> is a frame-type folder and every light under it
        /// then looks like a shared library. Counted apart from <see cref="PathExcluded"/> because
        /// reporting the two as one number says "you excluded these" when the answer is "look at your
        /// root", which is a twenty-minute diagnosis instead of a one-line fix.</summary>
        int NoSessionDir,
        int ProductExcluded,
        int Duplicates,
        int SessionsTooSmall,
        int Sessions,
        int Lights,
        FrameMetaSidecarStats? Sidecar = null)
    {
        /// <summary>Frames the scan dropped because the capture software or the observer had already
        /// marked them rejected (<see cref="CaptureRejection"/>). An init property rather than a
        /// constructor parameter: this record is public surface in a packed library, and a defaulted
        /// positional parameter is a binary break.</summary>
        public int RejectedAtCapture { get; init; }

        /// <summary>The sessions <see cref="DatasetBuildOptions.ExcludedSessions"/> left out, by id, so a
        /// listed id that names none of them can be reported (a typo there is a session silently kept).</summary>
        public ImmutableArray<string> ExcludedSessionIds { get; init; } = [];
    }

    /// <summary>
    /// Every frame one scan of the archive roots found, with the root it was found under, and what the
    /// sources applied on the way (sidecar filters, frames rejected at capture, map sidecars left out by name).
    /// </summary>
    public sealed record ArchiveScan(
        ImmutableArray<(FrameInfo Frame, string Root)> Frames, FrameMetaSidecarStats Sidecar, int RejectedAtCapture,
        int MapSidecarsSkipped = 0);

    /// <summary>
    /// The one header-only scan of every archive root, for the build, its discovery listing and the
    /// coverage report alike (three loops used to do it, so a bake scanned the archive twice). Headers
    /// an earlier scan stored come from the root's <see cref="FitsHeaderIndex"/> when
    /// <see cref="DatasetBuildOptions.UseHeaderIndex"/> is on.
    /// </summary>
    /// <remarks>
    /// <b>Nothing is excluded here, and it cannot be:</b> the same frames feed calibration grouping, and
    /// a calibration frame under an excluded folder still calibrates (only LIGHTS are dropped by
    /// <see cref="DatasetBuildOptions.ExcludePathSegments"/>, in <see cref="GroupSessions"/>). Skipping
    /// those files before reading them would silently change which calibration a session gets.
    /// </remarks>
    public static async Task<ArchiveScan> ScanAsync(
        DatasetBuildOptions options, ILogger? logger = null, IProgress<string>? progress = null,
        string progressTag = "dataset", CancellationToken cancellationToken = default)
    {
        var frames = ImmutableArray.CreateBuilder<(FrameInfo Frame, string Root)>();
        var sidecar = FrameMetaSidecarStats.Empty;
        var rejectedAtCapture = 0;
        var suspectedCloud = 0;
        var mapSidecars = 0;
        foreach (var root in options.ArchiveRoots)
        {
            // Headers remembered from the last scan of this root: an unchanged file is parsed from its
            // stored header rather than read, which on a hard disk is a seek saved per file.
            var index = options.UseHeaderIndex
                ? FitsHeaderIndex.Load(FitsHeaderIndex.PathFor(options.HeaderIndexDirectory, root), logger)
                : null;
            var source = new FitsFolderFrameSource(root, true) { HeaderIndex = index };
            await foreach (var frame in source.EnumerateAsync(cancellationToken))
            {
                frames.Add((frame, root));
            }
            // Read after enumerating: the counters accumulate as frames stream past.
            sidecar = sidecar.Add(source.SidecarStats);
            rejectedAtCapture += source.RejectedAtCapture;
            suspectedCloud += source.SuspectedCloudSkipped;
            mapSidecars += source.MapSidecarsSkipped;
            index?.Save(logger);
            var fromIndex = index is null ? "" : $" ({index.Hits} from the header index, {index.Misses} read)";
            progress?.Report($"[{progressTag}] scanned {root}: {frames.Count} FITS headers so far{fromIndex}");
            logger?.LogInformation("Scanned {Root}: {Count} FITS headers so far{FromIndex}", root, frames.Count, fromIndex);
        }
        if (sidecar.Malformed > 0)
        {
            logger?.LogWarning("{Count} {FileName} sidecar(s) could not be parsed and were ignored", sidecar.Malformed, FrameMetaSidecarResolver.FileName);
        }
        if (suspectedCloud > 0)
        {
            logger?.LogInformation(
                "{Count} frame(s) skipped: named '{Prefix}...', a frame the session suspects is cloud (confirm or keep it in the viewer)",
                suspectedCloud, CaptureRejection.SuspectedCloudPrefix);
        }
        if (rejectedAtCapture > 0)
        {
            logger?.LogInformation(
                "{Count} frame(s) skipped: named '{Prefix}...', which is how N.I.N.A. and this archive mark a frame rejected at capture",
                rejectedAtCapture, CaptureRejection.RejectedPrefix);
        }
        if (mapSidecars > 0)
        {
            logger?.LogInformation("{Count} map sidecar(s) left out by name: a rejection, standard-error or similar map an earlier stack wrote, not a frame", mapSidecars);
        }
        return new ArchiveScan(frames.ToImmutable(), sidecar, rejectedAtCapture, mapSidecars);
    }

    /// <summary>Enumerates all archive roots (header-only reads) and groups into sessions.</summary>
    public static async Task<(ImmutableArray<ImagingSession> Sessions, DiscoveryStats Stats)> DiscoverAsync(
        DatasetBuildOptions options, ILogger? logger = null, CancellationToken cancellationToken = default)
        => Discover(await ScanAsync(options, logger, cancellationToken: cancellationToken), options);

    /// <summary>Groups a scan's lights into sessions, carrying its sidecar and capture-rejection counts.</summary>
    public static (ImmutableArray<ImagingSession> Sessions, DiscoveryStats Stats) Discover(ArchiveScan scan, DatasetBuildOptions options)
    {
        var (sessions, stats) = GroupSessions(scan.Frames, options);
        return (sessions, stats with { Sidecar = scan.Sidecar, RejectedAtCapture = scan.RejectedAtCapture });
    }

    /// <summary>Pure grouping core (unit-testable without disk): gate → dedup → session grouping.</summary>
    public static (ImmutableArray<ImagingSession> Sessions, DiscoveryStats Stats) GroupSessions(
        IReadOnlyList<(FrameInfo Frame, string Root)> frames, DatasetBuildOptions options)
    {
        int notLight = 0, exposureOut = 0, instrumentExcluded = 0, softwareExcluded = 0, objectExcluded = 0, pathExcluded = 0, noSessionDir = 0, productExcluded = 0, duplicates = 0;
        var seen = new HashSet<(string Camera, DateTimeOffset Start, TimeSpan Exposure, int Width, int Height)>();
        // Grouped per target AND per filter as well as per directory + camera: a single dated LIGHT
        // folder routinely holds several pointings distinguished only by OBJECT, and on a mono
        // narrowband night it holds both lines of one pointing distinguished only by FILTER. Mixing
        // either breaks registration and poisons the session-relative star-count gate; see the
        // remarks on ImagingSession for why the filter half matters even more than the target half.
        var bySession = new Dictionary<(string SessionDir, string Camera, string Target, string FilterName), (string Root, List<FrameInfo> Lights)>();

        foreach (var (frame, root) in frames)
        {
            switch (ClassifyLight(frame, options))
            {
                case LightGate.NotLight: notLight++; continue;
                case LightGate.ExposureOutOfRange: exposureOut++; continue;
                case LightGate.InstrumentExcluded: instrumentExcluded++; continue;
                case LightGate.SoftwareExcluded: softwareExcluded++; continue;
                case LightGate.ObjectExcluded: objectExcluded++; continue;
                case LightGate.Product: productExcluded++; continue;
            }
            if (IsUnderExcludedPath(frame.Path, root, options))
            {
                pathExcluded++;
                continue;
            }
            if (!seen.Add((frame.Meta.Instrument, frame.Meta.ExposureStartTime, frame.Meta.ExposureDuration, frame.Width, frame.Height)))
            {
                duplicates++;
                continue;
            }
            if (SessionDirOf(frame.Path, root) is not { } sessionDir)
            {
                pathExcluded++;
                continue;
            }
            var key = (sessionDir, frame.Meta.Instrument, TargetOf(frame), FilterOf(frame));
            if (!bySession.TryGetValue(key, out var entry))
            {
                bySession[key] = entry = (root, new List<FrameInfo>());
            }
            entry.Lights.Add(frame);
        }

        int tooSmall = 0, lightCount = 0;
        var excludedIds = options.ExcludedSessions.IsDefaultOrEmpty
            ? null
            : new HashSet<string>(options.ExcludedSessions, StringComparer.Ordinal);
        var excluded = ImmutableArray.CreateBuilder<string>();
        var sessions = ImmutableArray.CreateBuilder<ImagingSession>();
        foreach (var ((sessionDir, camera, target, filterName), (root, lights)) in bySession)
        {
            if (lights.Count < options.MinSubsPerSession)
            {
                tooSmall++;
                continue;
            }
            lights.Sort(static (a, b) => a.Meta.ExposureStartTime.CompareTo(b.Meta.ExposureStartTime));
            var relative = Path.GetRelativePath(root, sessionDir).Replace(Path.DirectorySeparatorChar, '/');
            var session = new ImagingSession(sessionDir, relative, camera, target, filterName, [.. lights]);
            // Left out HERE, before anything downstream sees the session: the split, the build and the
            // listing all take their sessions from this list, so one gate keeps it out of all three.
            if (DatasetSplitWriter.NamesSession(excludedIds, session.Id))
            {
                excluded.Add(session.Id);
                continue;
            }
            sessions.Add(session);
            lightCount += lights.Count;
        }
        // Deterministic order regardless of dictionary iteration: by portable id.
        sessions.Sort(static (a, b) => string.CompareOrdinal(a.Id, b.Id));
        excluded.Sort(StringComparer.Ordinal);

        var stats = new DiscoveryStats(
            frames.Count, notLight, exposureOut, instrumentExcluded, softwareExcluded, objectExcluded, pathExcluded,
            noSessionDir, productExcluded, duplicates, tooSmall, sessions.Count, lightCount)
        {
            ExcludedSessionIds = excluded.ToImmutable(),
        };
        return (sessions.ToImmutable(), stats);
    }

    /// <summary>The session-grouping target key: the trimmed OBJECT header, or empty when unset.</summary>
    private static string TargetOf(FrameInfo frame) => frame.Meta.ObjectName?.Trim() ?? "";

    /// <summary>
    /// The session-grouping filter key, which is exactly <see cref="Filter.IdentityKey"/> (shared
    /// with the sidecar's does-this-frame-already-have-a-filter test, so the two cannot disagree
    /// about what counts as "no filter"). A frame whose <c>FILTER</c> header is missing entirely can
    /// still carry one here: <see cref="FrameMetaSidecarResolver"/> fills it in at scan time from a
    /// hand-authored declaration, which is how a manually screwed-in filter gets grouped at all.
    ///
    /// <para>Raw text is compared verbatim (ordinal, as <see cref="TargetOf"/> compares OBJECT),
    /// which can over-split if one directory's capture software spelled one filter two ways. That
    /// is tolerable in a way a merge is not: an over-split session still registers to a valid
    /// master, and any remainder falling under <c>MinSubsPerSession</c> is dropped through the
    /// reported <see cref="DiscoveryStats.SessionsTooSmall"/> counter rather than silently. Every
    /// recognised filter is immune regardless, since the canonical name already folds "Ha", "ha"
    /// and "H-alpha" onto one key.</para>
    /// </summary>
    private static string FilterOf(FrameInfo frame) => frame.Meta.Filter.IdentityKey;

    private enum LightGate { Pass, NotLight, ExposureOutOfRange, InstrumentExcluded, SoftwareExcluded, ObjectExcluded, Product }

    private static LightGate ClassifyLight(FrameInfo frame, DatasetBuildOptions options)
    {
        if (frame.FrameType != FrameType.Light)
        {
            return LightGate.NotLight;
        }
        // A stacked product is never a raw sub, whatever tool authored it: TianWen's own outputs
        // carry STACK_N / SWCREATE markers, but a FOREIGN integration (e.g. PixInsight's
        // IMAGETYP='Master Light', which parses as FrameType.Light + IsMaster) has neither --
        // gate on the master flag itself so it can't be ingested as a session frame. This gate, not
        // an exposure cap, is what keeps a live stack's accumulated EXPTIME out (FrameInfo.IsIntegration).
        if (frame.IsMaster || frame.IsIntegration || IntegrationFitsWriter.IsTianWenProduct(frame.Meta.SWCreator, frame.Meta.SWModifier))
        {
            return LightGate.Product;
        }
        if (frame.Meta.ExposureDuration < options.MinExposure
            || options.MaxExposure is { } maxExposure && frame.Meta.ExposureDuration > maxExposure)
        {
            return LightGate.ExposureOutOfRange;
        }
        if (FileSystemName.MatchesSimpleExpression(options.ExcludeInstrumePattern, frame.Meta.Instrument, ignoreCase: true))
        {
            return LightGate.InstrumentExcluded;
        }
        // SWCREATE include-filter (lights only): keep only lights authored by matching software. An
        // empty pattern disables it; a set pattern (e.g. "*N.I.N.A.*") drops SharpCap/other captures
        // that carry Light-like headers. Calibration frames are never filtered here (GroupCalibration
        // ignores authoring software), so a master dark from any tool still resolves.
        if (options.SoftwareIncludePattern.Length > 0
            && !FileSystemName.MatchesSimpleExpression(options.SoftwareIncludePattern, frame.Meta.SWCreator, ignoreCase: true))
        {
            return LightGate.SoftwareExcluded;
        }
        // Empty pattern disables the gate (MatchesSimpleExpression("", x) only matches empty x,
        // which would never fire on a real OBJECT, but guard explicitly for clarity).
        if (options.ExcludeObjectPattern.Length > 0
            && FileSystemName.MatchesSimpleExpression(options.ExcludeObjectPattern, TargetOf(frame), ignoreCase: true))
        {
            return LightGate.ObjectExcluded;
        }
        return LightGate.Pass;
    }

    internal static bool IsUnderExcludedPath(string path, string root, DatasetBuildOptions options)
    {
        var relative = Path.GetRelativePath(root, path);
        if (relative.StartsWith("..", StringComparison.Ordinal))
        {
            return true; // outside the root it was reported under, never ingest
        }
        var directory = Path.GetDirectoryName(relative) ?? "";
        foreach (var segment in EnumerateDirSegments(directory))
        {
            foreach (var pattern in options.ExcludePathSegments)
            {
                if (FileSystemName.MatchesSimpleExpression(pattern, segment.Span, ignoreCase: true))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>The session directory owning a frame: the parent of the shallowest frame-type
    /// folder in its relative path, or the file's own directory when frames sit loose. Returns
    /// null for shared libraries (frame-type folder directly under the root) and for files
    /// directly in the root.</summary>
    internal static string? SessionDirOf(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        if (relative.StartsWith("..", StringComparison.Ordinal))
        {
            return null;
        }
        var components = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var dirCount = components.Length - 1; // last component is the file name
        for (var i = 0; i < dirCount; i++)
        {
            if (FrameDirNames.Contains(components[i]))
            {
                return i > 0 ? Path.Combine(root, Path.Combine(components[..i])) : null;
            }
        }
        return dirCount > 0 ? Path.Combine(root, Path.Combine(components[..dirCount])) : null;
    }

    private static IEnumerable<ReadOnlyMemory<char>> EnumerateDirSegments(string relativePath)
    {
        var start = 0;
        for (var i = 0; i <= relativePath.Length; i++)
        {
            if (i == relativePath.Length || relativePath[i] == Path.DirectorySeparatorChar || relativePath[i] == Path.AltDirectorySeparatorChar)
            {
                if (i > start)
                {
                    yield return relativePath.AsMemory(start, i - start);
                }
                start = i + 1;
            }
        }
    }
}
