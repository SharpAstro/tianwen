using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.IO;

namespace TianWen.Lib.Imaging.Calibration;

/// <summary>
/// <see cref="IFrameSource"/> that enumerates FITS frames in a folder. Supports
/// <c>.fits</c>, <c>.fit</c>, and gzip-compressed <c>.fits.gz</c> / <c>.fit.gz</c>
/// extensions. Order is case-insensitive lexicographic by path so enumerations
/// are deterministic across runs (matters for reference-frame selection in
/// Phase 5).
/// </summary>
/// <remarks>
/// <para>Header-only reads via <see cref="Image.TryReadFitsHeader"/>; the FITS.Lib
/// 4.5.1 <c>Fits.ReadHDUHeaderOnly</c> call skips the data block, so a 100-frame
/// folder scan stays kilobyte-scale rather than allocating 3.6 GB of throwaway
/// pixel buffers.</para>
///
/// <para><b>Sidecar declarations are applied here, at the source, and that layering is
/// load-bearing.</b> A <see cref="FrameMetaSidecar"/> supplies a filter for frames whose capture
/// software never wrote one (a hand-fitted filter: see its remarks). Applying it in one consumer
/// instead would be actively harmful rather than merely incomplete, because a flat is ranked by its
/// filter first (<c>CalibrationResolver.FlatRank</c>): give the lights a filter while their flats keep
/// none, and their own flats go behind any other that names it, however old, which is a worse
/// outcome than leaving both blank. Lights and their calibration frames have to learn it together,
/// so it belongs on the path they share.</para>
/// </remarks>
public sealed class FitsFolderFrameSource : IFrameSource
{
    /// <summary>Extensions recognized as FITS. Matched case-insensitively.</summary>
    public static readonly string[] FitsExtensions = [".fits", ".fit", ".fits.gz", ".fit.gz", ".fz"];

    private readonly string _folder;
    private readonly bool _recursive;
    private readonly FrameMetaSidecarResolver? _sidecars;
    private int _filterFilled;
    private int _filterAlreadyPresent;
    private int _rejectedAtCapture;
    private int _suspectedCloudSkipped;
    private int _excludedSkipped;
    private int _mapSidecarsSkipped;

    /// <param name="folder">Folder to scan. Must exist.</param>
    /// <param name="recursive">If true, descend into subdirectories. Default false.</param>
    /// <param name="useSidecars">Apply <see cref="FrameMetaSidecar"/> declarations found under
    /// <paramref name="folder"/>. On by default, and deliberately so: a manually fitted filter is
    /// invisible to every consumer of this source, not just one, and a declaration that reached the
    /// lights but not their flats would be worse than none at all (see the class remarks).</param>
    /// <exception cref="ArgumentNullException"><paramref name="folder"/> is null.</exception>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist on disk.</exception>
    public FitsFolderFrameSource(string folder, bool recursive = false, bool useSidecars = true)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (!Directory.Exists(folder))
        {
            throw new DirectoryNotFoundException($"Folder not found: {folder}");
        }
        _folder = folder;
        _recursive = recursive;
        _sidecars = useSidecars ? new FrameMetaSidecarResolver(folder) : null;
    }

    /// <summary>What the sidecars contributed to the most recent enumeration. Meaningful only after
    /// enumerating; a caller reports it so a declaration is never silently inert.</summary>
    public FrameMetaSidecarStats SidecarStats => new(
        _sidecars?.FilesLoaded ?? 0, _sidecars?.FilesMalformed ?? 0, _filterFilled, _filterAlreadyPresent);

    /// <summary>Frames the most recent enumeration dropped because they were marked rejected at
    /// capture (<see cref="CaptureRejection"/>). Meaningful only after enumerating, and reported by
    /// the caller: a scan that silently drops frames is indistinguishable from an archive that never
    /// had them.</summary>
    public int RejectedAtCapture => _rejectedAtCapture;

    /// <summary>Frames the most recent enumeration left out because they are named
    /// <see cref="CaptureRejection.SuspectedCloudPrefix"/> (#1977) and <see cref="IncludeSuspectedCloud"/> is off.
    /// Counted apart from <see cref="RejectedAtCapture"/>: a suspicion is not a rejection.</summary>
    public int SuspectedCloudSkipped => _suspectedCloudSkipped;

    /// <summary>Keep frames named <c>MAYBE_CLOUD_</c> instead of skipping them before the header read. Off by default.</summary>
    public bool IncludeSuspectedCloud { get; init; }

    /// <summary>A folder under the scanned one whose files are never frames of the scan, skipped before the header read: a
    /// project's own folder (<c>workdir</c>) holds masters and results, which a scan of the capture must not take as lights.</summary>
    public string? ExcludedFolder { get; init; }

    /// <summary>A folder whose map sidecars are left out like any other but not counted in <see cref="MapSidecarsSkipped"/>: the
    /// stacker's output folder, whose files the scan drops after the read as earlier runs' products, never as maps of this capture.</summary>
    public string? UncountedMapFolder { get; init; }

    /// <summary>Map sidecars (<see cref="IntegrationFitsWriter.IsMapSidecarPath"/>) the most recent enumeration left out before the header read, those under <see cref="UncountedMapFolder"/> apart.</summary>
    public int MapSidecarsSkipped => _mapSidecarsSkipped;

    /// <summary>FITS files the most recent enumeration left out because they are under <see cref="ExcludedFolder"/>.</summary>
    public int ExcludedSkipped => _excludedSkipped;

    /// <summary>
    /// Headers remembered from earlier scans (<see cref="FitsHeaderIndex"/>): an unchanged file is
    /// parsed from its stored header instead of being read. The caller loads and saves it.
    /// </summary>
    public FitsHeaderIndex? HeaderIndex { get; init; }

    /// <summary>Told after each FITS file the enumeration has looked at (read, or left out before the read), with how many it will look at in all.</summary>
    public Action<int, int>? Progress { get; init; }

    /// <inheritdoc/>
    public async IAsyncEnumerable<FrameInfo> EnumerateAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // FileEnumeration is lazy, so the directory scan streams. It also refuses to enter reparse
        // points (the organized archive's junction farm used to be scanned once per link) and skips
        // a folder it cannot read instead of aborting a multi-hour walk; see its remarks.
        var excludedFolder = ExcludedFolder is null ? null : Path.GetFullPath(ExcludedFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var excludedWithSeparator = excludedFolder is null ? null : excludedFolder + Path.DirectorySeparatorChar;
        var uncountedMapsWithSeparator = UncountedMapFolder is null
            ? null
            : Path.GetFullPath(UncountedMapFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var stamps = FileEnumeration.EnumerateFileStamps(_folder, FitsExtensions, _recursive)
            .OrderBy(p => p.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var looked = 0;
        foreach (var stamp in stamps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Progress?.Invoke(looked++, stamps.Count);
            if (excludedWithSeparator is not null && Path.GetFullPath(stamp.Path).StartsWith(excludedWithSeparator, PathComparison))
            {
                _excludedSkipped++;
                continue;
            }
            // Before the header read, because the answer is in the name and the read is the cost.
            // A frame graded out at the telescope stays out of every consumer of this source: the
            // stacker, the calibration resolver and the dataset bake all enumerate through here.
            if (CaptureRejection.IsRejectedAtCapture(stamp.Path))
            {
                _rejectedAtCapture++;
                continue;
            }
            // A map beside a master (rejection, coverage, bad pixel, saturation, standard error) is no
            // frame. Named before the read: since FITS.Lib 7.1 a .fits.gz one reads, which inflates it whole.
            if (IntegrationFitsWriter.IsMapSidecarPath(stamp.Path))
            {
                if (uncountedMapsWithSeparator is null || !Path.GetFullPath(stamp.Path).StartsWith(uncountedMapsWithSeparator, PathComparison))
                {
                    _mapSidecarsSkipped++;
                }
                continue;
            }
            // A suspicion, not a rejection (#1977): counted apart, and let through when asked.
            if (!IncludeSuspectedCloud && CaptureRejection.IsSuspectedCloud(stamp.Path))
            {
                _suspectedCloudSkipped++;
                continue;
            }
            var info = await Task.Run(() => TryReadFrameInfo(stamp), cancellationToken);
            if (info is not null)
            {
                yield return ApplySidecar(info);
            }
        }

        Progress?.Invoke(stamps.Count, stamps.Count);
    }

    /// <summary>
    /// Fills in a declared filter when, and only when, the frame recorded none of its own.
    ///
    /// <para><b>Fill-only, never override.</b> The problem this solves is an absent <c>FILTER</c>
    /// card, so filling is sufficient, and it makes the mechanism incapable of relabelling a frame
    /// that told the truth about itself. Correcting a header that is present but wrong is a
    /// different and much rarer job, and it wants a deliberate rewrite of the file rather than a
    /// declaration that silently disagrees with what is in the frame.</para>
    /// </summary>
    private FrameInfo ApplySidecar(FrameInfo frame)
    {
        if (_sidecars?.ResolveForFrame(frame.Path) is not { Filter: { Length: > 0 } declared })
        {
            return frame;
        }
        if (frame.Meta.Filter.IdentityKey.Length > 0)
        {
            _filterAlreadyPresent++;
            return frame;
        }
        _filterFilled++;
        // Canonicalised exactly as Image.Fits.cs canonicalises a real FILTER card, so a declared
        // "Ha" and a recorded "Ha" are indistinguishable downstream.
        var filter = Filter.FromName(declared) with { RawName = declared };
        return frame with { Meta = frame.Meta with { Filter = filter } };
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private FrameInfo? TryReadFrameInfo(FileStamp stamp)
    {
        if (HeaderIndex is { } index)
        {
            if (index.TryGet(stamp, out var stored) && Image.TryReadFitsHeaderFromBytes(stamp.Path, stored, out var fromIndex))
            {
                return fromIndex;
            }

            if (!Image.TryReadFitsHeader(stamp.Path, out var read, out var replayable))
            {
                return null;
            }
            index.Remember(stamp, replayable, read);
            return read;
        }

        return Image.TryReadFitsHeader(stamp.Path, out var info) ? info : null;
    }
}
