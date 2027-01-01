using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.Comets;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.IO;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>What a group of a detected capture is (#2553).</summary>
public enum DetectedGroupKind
{
    /// <summary>Light frames of one target, exposure, filter and gain.</summary>
    Lights,

    /// <summary>Dark frames of one exposure, gain and camera.</summary>
    Darks,

    /// <summary>Flat frames of one filter and camera.</summary>
    Flats,

    /// <summary>Bias frames.</summary>
    Bias,

    /// <summary>Dark flats (flat darks): darks of the flats' exposure.</summary>
    FlatDarks,

    /// <summary>A comet track file (<see cref="CometTrack"/>).</summary>
    CometTrack,

    /// <summary>The files a person should look at: those whose kind is a guess, and lights no dark matches. Each also stays in
    /// the group of the kind it was taken for.</summary>
    NeedsALook,

    /// <summary>Files the stack does not take: a focus run, a scout, a processed product, and what the person left out.</summary>
    NotStacked,
}

/// <summary>What a light's grade reads as among the graded lights of its group (<see cref="LightGrading.Verdict"/>).</summary>
/// <param name="Share">The grade's share, in [0, 1], that the file list shows (<see cref="LightGradeVerdict.Shown"/>).</param>
/// <param name="Causes">What the grade found wrong, if anything.</param>
public readonly record struct DetectedGrade(float Share, GradeCause Causes);

/// <summary>One file of a detected capture, with the kind it was taken for and why.</summary>
/// <param name="Place">The file's place inside the capture folder, forward slashes: what a reassignment names it by.</param>
/// <param name="FullPath">The file's full path.</param>
/// <param name="Kind">What the file is taken for: the person's reassignment, else the detection. <see cref="FrameType.None"/>
/// for a file left out, and for a comet track.</param>
/// <param name="DetectedKind">What the detection took it for before any reassignment.</param>
/// <param name="Why">Why, in words: <c>IMAGETYP = Light</c>, <c>no IMAGETYP; folder named darks</c>, <c>no IMAGETYP; even field at
/// 48 % of full scale</c>, <c>set by you (detected: Light)</c>.</param>
/// <param name="Unsure">The kind is a guess from the pixels, not read off the cards or the folder's name.</param>
/// <param name="Reassigned">The person set the kind.</param>
/// <param name="ExposureSeconds">The exposure; 0 where the file says none.</param>
/// <param name="Filter">The filter as the file names it; empty where it names none.</param>
/// <param name="SensorTemperatureC">The sensor temperature; NaN where the file says none.</param>
/// <param name="Gain">The gain; -1 where the file says none.</param>
/// <param name="Camera">The camera; empty where the file says none.</param>
/// <param name="Grade">A light's grade; null for another kind, and for a light not graded.</param>
/// <param name="Note">A thing to look at that is not the kind: no dark matches this light. Null otherwise.</param>
/// <param name="IsCometTrack">The file is a comet track, not a frame.</param>
/// <param name="Colour">The camera is colour (a Bayer or colour sensor); false for a mono one; null where the file says none.</param>
/// <param name="ObjectName">The object the file is of (the OBJECT card); empty where the file says none.</param>
/// <param name="Night">The night the file was taken, as its evening date; null where the file says no start time.</param>
/// <param name="KindUnknown">The cards and the folder's name leave the kind open and the pixels were not read: <see cref="Kind"/> is
/// <see cref="FrameType.None"/> until the person sets it (or asks for the pixels, <see cref="CaptureDetectionOptions.GuessKindFromPixels"/>).</param>
/// <param name="Cfa">The Bayer pattern as the sensor type and offsets give it (<c>RGGB</c>, <c>GRBG</c>, <c>GBRG</c>, <c>BGGR</c>); empty for a mono, direct-colour or unknown sensor.</param>
/// <param name="Guiding">The guiding of this file's own exposure as its cards state it (GUIDERMS, GUIDEPK, GUIDEN); null where it states none.</param>
/// <param name="IsFinishedMaster">The file is a finished calibration master of another program (<see cref="FrameInfo.IsMaster"/>), which the stack takes as it is and never combines with raw frames.</param>
public sealed record DetectedFile(
    string Place,
    string FullPath,
    FrameType Kind,
    FrameType DetectedKind,
    string Why,
    bool Unsure,
    bool Reassigned,
    double ExposureSeconds,
    string Filter,
    float SensorTemperatureC,
    int Gain,
    string Camera,
    DetectedGrade? Grade = null,
    string? Note = null,
    bool IsCometTrack = false,
    bool? Colour = null,
    string Cfa = "",
    string ObjectName = "",
    DateOnly? Night = null,
    bool KindUnknown = false,
    GuidingStats? Guiding = null,
    bool IsFinishedMaster = false)
{
    /// <summary>A person should look at this file: its kind is a guess, or it has a note.</summary>
    public bool NeedsALook => Unsure || Note is not null;
}

/// <summary>A group of a detected capture: what it is, its detail in words, and its files.</summary>
/// <param name="Kind">What the group is.</param>
/// <param name="Title">The group's name: <c>Lights</c>, <c>Darks</c>, <c>Needs a look</c>.</param>
/// <param name="Detail">What sets the group apart: <c>10P/Tempel 2 · 60 s · IDAS LPS-D3 · gain 1600</c>; empty for a group of one kind.</param>
/// <param name="Files">The group's files, in the order of their places.</param>
/// <param name="ObjectName">For a lights group: the object (the OBJECT card) its lights are of; empty for another group and for lights that name none.</param>
/// <param name="Nights">For a lights group: on how many nights its lights were taken.</param>
/// <param name="Slug">For a lights group: the name the stack gives that group's results (<see cref="LightGroupKey.Slug"/>), which an image that starts from one of them names; empty for another group.</param>
/// <param name="IsComet">For a lights group: its object's OBJECT card is a comet designation (<see cref="CometDesignation.TryParse"/>, the rule <see cref="CometTrackRequest.TryBuild"/> reads it by), so the group says <c>10P/Tempel 2, a comet</c>.</param>
public sealed record DetectedGroup(DetectedGroupKind Kind, string Title, string Detail, ImmutableArray<DetectedFile> Files, string Slug = "", string ObjectName = "", int Nights = 0, bool IsComet = false)
{
    /// <summary>The group as one line: <c>Lights · 10P/Tempel 2 · 60 s · IDAS LPS-D3 · gain 1600</c>.</summary>
    public string Heading => Detail.Length == 0 ? Title : Title + " · " + Detail;
}

/// <summary>What a capture folder holds (<see cref="CaptureDetection.DetectAsync"/>).</summary>
/// <param name="Folder">The capture folder.</param>
/// <param name="Groups">The groups found, lights first, then the calibration, the comet track, what needs a look, what is not stacked.</param>
/// <param name="Notes">What the scan left out, in words (an integration, a map).</param>
/// <param name="LightFrames">The lights the scan read, with the person's reassignments laid over them (default where the capture was not scanned): handed on so Inspect plans
/// the stack's groups without reading every header again.</param>
public sealed record DetectedCapture(string Folder, ImmutableArray<DetectedGroup> Groups, ImmutableArray<string> Notes, ImmutableArray<FrameInfo> LightFrames = default)
{
    /// <summary>Every file once, in the order of its place, with the kind it is taken for.</summary>
    public ImmutableArray<DetectedFile> Files => [.. Groups
        .Where(static group => group.Kind != DetectedGroupKind.NeedsALook)
        .SelectMany(static group => group.Files)
        .OrderBy(static file => file.Place, StringComparer.OrdinalIgnoreCase)];
}

/// <summary>How far the header walk of a capture folder is (<see cref="CaptureDetectionOptions.Progress"/>).</summary>
/// <param name="Read">Files looked at so far.</param>
/// <param name="Total">Files the walk will look at.</param>
public readonly record struct CaptureReadProgress(int Read, int Total);

/// <summary>The grading run so far (<see cref="CaptureGradingOptions.Progress"/>).</summary>
/// <param name="Done">Lights looked at so far.</param>
/// <param name="Total">Lights the run will look at.</param>
/// <param name="Grades">The verdict of each light graded so far, by place, read against the lights graded so far of its group.</param>
public readonly record struct CaptureGradeProgress(int Done, int Total, IReadOnlyDictionary<string, DetectedGrade> Grades);

/// <summary>A grading run's answer (<see cref="CaptureDetection.GradeWithReadingsAsync"/>): the verdicts, and the readings they were made from.</summary>
/// <param name="Verdicts">Each graded light's verdict, by place.</param>
/// <param name="Readings">Each graded light's whole reading (its frame metrics and sky level), by place: what Inspect draws from.</param>
public sealed record CaptureGrading(IReadOnlyDictionary<string, DetectedGrade> Verdicts, ImmutableDictionary<string, LightGrade> Readings);

/// <summary>How <see cref="CaptureDetection.GradeAsync(DetectedCapture, CaptureGradingOptions?, CancellationToken)"/> runs.</summary>
public sealed record CaptureGradingOptions
{
    /// <summary>The most lights read at once: a frame is a dozen megabytes or more, and the run is in the background.</summary>
    public int MaxParallel { get; set; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    /// <summary>Told each few frames and at the end.</summary>
    public IProgress<CaptureGradeProgress>? Progress { get; set; }

    /// <summary>How a light's pixels are read; tests count the reads through it. Null reads the FITS file.</summary>
    internal Func<string, Image?>? PixelReader { get; set; }
}

/// <summary>How <see cref="CaptureDetection.DetectAsync"/> runs.</summary>
public sealed record CaptureDetectionOptions
{
    /// <summary>The kinds the person set (the stack step's <see cref="StackSettings.Reassign"/>); they stand over the detection.</summary>
    public ImmutableArray<FrameReassignment> Reassigned { get; set; } = [];

    /// <summary>
    /// Grade each light (<see cref="LightGrading"/>): reads the pixels of every light up to <see cref="MaxGradedLights"/>. Off: a detection is
    /// an inventory of the folder, answered from the FITS headers and the folder names, and grading is the workbench's
    /// (<see cref="CaptureDetection.GradeAsync"/>).
    /// </summary>
    public bool GradeLights { get; set; }

    /// <summary>Guess the kind of a file the cards and the folder leave open from its pixels. Off, such a file is listed as <see cref="DetectedFile.KindUnknown"/> and no pixel is read.</summary>
    public bool GuessKindFromPixels { get; set; }

    /// <summary>Told after each file the folder walk has looked at, with how many it will look at in all: the inventory's progress line.</summary>
    public IProgress<CaptureReadProgress>? Progress { get; set; }

    /// <summary>How a file's pixels are read, for the pixel guess and the grade; tests count the reads through it. Null reads the FITS file.</summary>
    internal Func<string, Image?>? PixelReader { get; set; }

    /// <summary>The most lights graded of each light group, taken evenly through that group's run; the rest show no grade. A grade finds stars in a frame, which costs a second or so.</summary>
    public int MaxGradedLights { get; set; } = 48;
}

/// <summary>
/// What a capture folder holds (#2553): lights, darks, flats, bias, a comet track, each file's kind and why, and the files to
/// look at. Read off the FITS cards first (<c>IMAGETYP</c>, exposure, filter, temperature, gain, camera), then the folder
/// names, then, for a file both leave unsure, its pixels.
/// </summary>
/// <remarks>
/// <para><b>One scan, one matcher.</b> The files are the stack's own scan (<see cref="StackingPipeline.ScanFramesAsync"/>, which
/// leaves out <c>workdir</c>, maps and integrations, and hands another program's finished masters on apart), the kinds are the scan's frame types
/// (<see cref="FrameTypeEx.FromFITSValue"/> read them, and <see cref="FolderFrameKind"/> where a file states none), the calibration sets are
/// <see cref="CalibrationResolver.GroupCalibration"/>'s, and a light has a dark when <see cref="CalibrationResolver.BestDark"/>
/// finds one, which takes the raw darks of a night before another program's finished one of the same cards, as the stack does
/// (<see cref="CalibrationResolver.FinishedMasterDays"/>). There is no second classifier: what this says a frame is, is what the stack will take it for, except where
/// the person reassigned it, which the stack takes too.</para>
/// <para><b>A guess from the pixels is always marked unsure</b> and gathered under Needs a look, since a frame the cards and
/// the folder leave open is one only a person can settle. The rule is plain (an even field mid-scale is a flat, a
/// near-black frame of no exposure a bias, stars a light); its numbers are the constants below.</para>
/// </remarks>
public static class CaptureDetection
{
    /// <summary>The share of full scale the middle of a flat sits within.</summary>
    internal const double FlatLevelLow = 0.10, FlatLevelHigh = 0.95;

    /// <summary>A field is even when its darker tenth is at least this share of its brighter tenth.</summary>
    internal const double EvenFieldRatio = 0.55;

    /// <summary>A frame is near black under this share of full scale.</summary>
    internal const double NearBlack = 0.10;

    /// <summary>A pixel is a star's when it stands this many noise widths above the median; a frame is "with stars" when more than <see cref="StarShare"/> of its pixels do.</summary>
    internal const double StarSigmas = 20, StarShare = 0.0005;

    /// <summary>
    /// What <paramref name="folder"/> holds. Refuses (throws) a folder that is not there.
    /// </summary>
    /// <param name="folder">The capture folder.</param>
    /// <param name="options">How to run; null is the defaults.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public static async Task<DetectedCapture> DetectAsync(string folder, CaptureDetectionOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        options ??= new CaptureDetectionOptions();
        var root = Path.GetFullPath(folder);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"the capture folder {root} does not exist");
        }

        // The stack's own scan, with no reassignment: the detection is what the cards and the folder say, and the person's
        // word is laid over it below, so both can be shown.
        var scan = await StackingPipeline.ScanFramesAsync(root, outputDir: null, includeIntegrations: false, includeSuspectedCloud: false, reassigned: default, cancellationToken, options.Progress);
        var kinds = FrameReassignment.LookupOf(options.Reassigned);
        var files = new List<(FrameInfo Frame, DetectedFile File)>();
        foreach (var (frame, isMaster) in scan.Frames.Select(static frame => (Frame: frame, IsMaster: false)).Concat(scan.Masters.Select(static master => (Frame: master, IsMaster: true)))
            .OrderBy(static each => each.Frame.Path, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var place = FrameReassignment.PlaceOf(root, frame.Path) ?? Path.GetFileName(frame.Path);
            var (detected, why, unsure) = await KindOfAsync(frame, options, cancellationToken);
            var kind = detected;
            var reassigned = kinds.TryGetValue(place, out var set);
            if (reassigned)
            {
                kind = set;
                why = $"set by you (detected: {NameOf(detected)}; {why})";
                unsure = false;
            }

            var meta = frame.Meta;
            var unknown = unsure && detected == FrameType.None;
            files.Add((frame with { Meta = meta with { FrameType = kind } }, new DetectedFile(
                place, frame.Path, kind, detected, why, unsure, reassigned,
                meta.ExposureDuration.TotalSeconds,
                meta.Filter.IdentityKey.Length > 0 ? meta.Filter.RawName ?? meta.Filter.DisplayName : string.Empty,
                meta.CCDTemperature, meta.Gain, meta.Instrument ?? string.Empty,
                ObjectName: meta.ObjectName.Trim(), Night: NightOf(meta), KindUnknown: unknown && !reassigned, Guiding: meta.Guiding, IsFinishedMaster: isMaster,
                Colour: meta.SensorType switch { SensorType.Monochrome => false, SensorType.Unknown => null, _ => true },
                Cfa: meta.SensorType == SensorType.RGGB ? (meta.BayerOffsetX & 1, meta.BayerOffsetY & 1) switch { (0, 0) => "RGGB", (1, 0) => "GRBG", (0, 1) => "GBRG", _ => "BGGR" } : string.Empty)));
        }

        var notes = NotesOf(scan);
        var groups = new List<DetectedGroup>();
        var lights = files.Where(static each => each.File.Kind == FrameType.Light).ToList();
        var calibration = CalibrationResolver.GroupCalibration(files.Select(static each => each.Frame));
        var gradeOf = options.GradeLights ? await GradeAsync(lights, options.MaxGradedLights, options.PixelReader, cancellationToken) : [];
        var withNotes = new Dictionary<string, DetectedFile>(StringComparer.OrdinalIgnoreCase);
        var matchedDarks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var set in lights.GroupBy(static each => LightGroupKey(each.Frame)).OrderBy(static set => set.Key, StringComparer.Ordinal))
        {
            var setFrames = set.Select(static each => each.Frame).ToList();
            var applied = PreCalibration.Across(setFrames, out _);
            var key = CalibrationResolver.SessionKey(setFrames);
            var dark = applied.HasFlag(CalibrationApplied.Dark)
                ? null
                : CalibrationResolver.BestDark(calibration.GetValueOrDefault(FrameType.Dark), setFrames[0], requireGainMatch: true, maxTempDelta: null, key);
            if (dark is not null)
            {
                foreach (var matched in dark.Frames)
                {
                    matchedDarks.Add(matched.Path);
                }
            }

            // "no dark at -2 °C": the grade the Import table shows, and the fact the Because cell and the callout are worded from.
            var noDark = !applied.HasFlag(CalibrationApplied.Dark) && dark is null
                ? key.TemperatureC is { } t ? $"no dark at {CaptureWords.Temperature(t)}" : "no dark"
                : null;
            var members = set
                .Select(each => each.File with
                {
                    Grade = gradeOf.GetValueOrDefault(each.File.Place),
                    Note = noDark,
                })
                .ToImmutableArray();
            foreach (var member in members.Where(static member => member.Note is not null))
            {
                withNotes[member.Place] = member;
            }

            var first = setFrames[0].Meta;
            var nights = members.Select(static member => member.Night).Where(static night => night is not null).Distinct().Count();
            var isComet = IsCometObject(first.ObjectName);
            groups.Add(new DetectedGroup(DetectedGroupKind.Lights, "Lights", LightsDetail(first, nights), members,
                Calibration.LightGroupKey.FromFrame(setFrames[0]).Slug(), first.ObjectName.Trim(), nights, isComet));
        }

        AddCalibration(groups, files, FrameType.Dark, DetectedGroupKind.Darks, "Darks", matchedDarks);
        AddCalibration(groups, files, FrameType.Flat, DetectedGroupKind.Flats, "Flats");
        AddCalibration(groups, files, FrameType.Bias, DetectedGroupKind.Bias, "Bias");
        AddCalibration(groups, files, FrameType.DarkFlat, DetectedGroupKind.FlatDarks, "Flat darks");

        var track = TracksIn(root);
        if (track.Length > 0)
        {
            groups.Add(new DetectedGroup(DetectedGroupKind.CometTrack, "Comet track", Join(Path.GetFileName(track[0].FullPath), "for a comet stack"), track));
        }

        var notStacked = files.Where(static each => each.File.Kind is not (FrameType.Light or FrameType.Dark or FrameType.Flat or FrameType.Bias or FrameType.DarkFlat))
            .Select(static each => each.File).ToImmutableArray();
        // A file of unknown kind is taken for none, so it sits among the files not stacked and is still one to look at.
        var look = groups.Where(static group => group.Kind is not (DetectedGroupKind.CometTrack))
            .SelectMany(static group => group.Files)
            .Concat(notStacked)
            .Where(static file => file.NeedsALook)
            .GroupBy(static file => file.Place, StringComparer.OrdinalIgnoreCase)
            .Select(static each => each.First())
            .OrderBy(static file => file.Place, StringComparer.OrdinalIgnoreCase)
            .ToImmutableArray();
        if (look.Length > 0)
        {
            groups.Add(new DetectedGroup(DetectedGroupKind.NeedsALook, "Needs a look", "not sure what these are", look));
        }

        if (notStacked.Length > 0)
        {
            groups.Add(new DetectedGroup(DetectedGroupKind.NotStacked, "Not stacked", string.Empty, notStacked));
        }

        // What the filter of a colour camera passes is said by its curve (WorkflowFacts.TwoLines), and that is asked where nothing can be waited for.
        if (lights.Any(static each => each.File is { Colour: true, Filter.Length: > 0 }))
        {
            await FilterCurveDatabase.LoadAsync(cancellationToken);
        }

        return new DetectedCapture(root, [.. groups], notes, [.. lights.Select(static each => each.Frame)]);
    }

    /// <summary>The detection answered in words, one line for a group and one for each file: the form the verb prints.</summary>
    public static IEnumerable<string> Describe(DetectedCapture capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        foreach (var group in capture.Groups)
        {
            yield return $"{group.Heading} ({group.Files.Length})";
            foreach (var file in group.Files)
            {
                var facts = Join(
                    file.ExposureSeconds > 0 ? Seconds(file.ExposureSeconds) : string.Empty,
                    file.Filter,
                    CaptureWords.Temperature(file.SensorTemperatureC),
                    GainOf(file.Gain),
                    file.Camera);
                var grade = file.Grade is { } g ? $"grade {Math.Round(g.Share * 100):0} %{(g.Causes != GradeCause.None ? " " + g.Causes.ToString().ToLowerInvariant() : string.Empty)}" : string.Empty;
                yield return "  " + Join(file.Place, NameOf(file.Kind) + (file.Unsure ? "?" : string.Empty), file.Why, facts, grade, file.Note ?? string.Empty);
            }
        }

        foreach (var note in capture.Notes)
        {
            yield return "note: " + note;
        }
    }

    /// <summary>The night a frame belongs to: <see cref="LightGrading.NightOf"/>, the one rule (the site's mean solar time, the timestamp's offset where the site is unknown); none for a frame that says no sensible time.</summary>
    internal static DateOnly? NightOf(in ImageMeta meta)
        => meta.ExposureStartTime.Year < 1990 ? null : LightGrading.NightOf(meta);

    /// <summary>What sets a lights group apart, in words: <c>10P/Tempel 2, a comet · 60 s · IDAS LPS-D3 · gain 1600 · 2 nights</c>. The one wording, so the calibration inspection names a group as the file list does.</summary>
    internal static string LightsDetail(in ImageMeta first, int nights) => Join(
        IsCometObject(first.ObjectName) ? first.ObjectName.Trim() + ", a comet" : first.ObjectName, Seconds(first.ExposureDuration.TotalSeconds), FilterOf(first), GainOf(first.Gain),
        nights > 0 ? (nights == 1 ? "1 night" : $"{nights} nights") : string.Empty);

    /// <summary>What sets the lights of a mosaic apart, in words: <c>Vela SNR, a mosaic · Optolong L-Ultimate · 2025-12-17, 60 s, gain 252</c>.</summary>
    /// <param name="name">What the names of its panels have in common; null where that says nothing.</param>
    /// <param name="first">One of the lights, for the filter.</param>
    /// <param name="which">Which of its lights these are: the night or nights, the exposure and the gain.</param>
    internal static string MosaicDetail(string? name, in ImageMeta first, string which) => Join(name is null ? "A mosaic" : name + ", a mosaic", FilterOf(first), which);

    /// <summary>The key the lights of one group share (target, set, camera): the one grouping, used by the detection and the calibration inspection.</summary>
    internal static string LightGroupKeyOf(FrameInfo frame) => LightGroupKey(frame);

    private static string NameOf(FrameType kind) => kind == FrameType.None ? "none" : kind.ToString();

    private static string Seconds(double seconds) => CaptureWords.Seconds(seconds);

    private static string GainOf(int gain) => gain >= 0 ? $"gain {gain}" : string.Empty;

    private static string FilterOf(ImageMeta meta) => meta.Filter.IdentityKey.Length > 0 ? meta.Filter.RawName ?? meta.Filter.DisplayName : string.Empty;

    private static string Join(params string?[] parts) => string.Join(" · ", parts.Where(static part => !string.IsNullOrWhiteSpace(part)));

    // The lights of one group share a target, an exposure, a filter, a gain, a camera and a frame shape.
    private static string LightGroupKey(FrameInfo frame)
        => $"{frame.Meta.ObjectName.Trim().ToUpperInvariant()}|{CalibrationEpochs.SetGroupKey(frame)}|{frame.Meta.Instrument}";

    private static ImmutableArray<string> NotesOf(StackingPipeline.FrameScan scan)
    {
        var notes = ImmutableArray.CreateBuilder<string>();
        if (scan.IntegrationsSkipped > 0)
        {
            notes.Add($"left out {scan.IntegrationsSkipped} integration(s) or other TianWen product(s)");
        }

        if (scan.RejectionMapsSkipped > 0)
        {
            notes.Add($"left out {scan.RejectionMapsSkipped} map sidecar(s) (rejection, coverage, bad pixel, saturation, standard error)");
        }

        if (scan.SuspectedCloudSkipped > 0)
        {
            notes.Add($"left out {scan.SuspectedCloudSkipped} frame(s) named MAYBE_CLOUD_");
        }

        if (scan.WorkdirSkipped > 0)
        {
            notes.Add($"left out {scan.WorkdirSkipped} file(s) under {StackingPipeline.WorkdirName}, the capture's project folder");
        }

        return notes.ToImmutable();
    }

    private static void AddCalibration(List<DetectedGroup> groups, List<(FrameInfo Frame, DetectedFile File)> files, FrameType kind, DetectedGroupKind groupKind, string title, HashSet<string>? matchedDarks = null)
    {
        // The calibration sets the stack's own scan finds are by sensor configuration (CalibrationEpochs.SetGroupKey):
        // exposure, filter (for flats), frame shape and gain. Finished masters of one configuration stand in a group of their own, after the raw frames.
        foreach (var set in files.Where(each => each.File.Kind == kind)
            .GroupBy(static each => (each.File.IsFinishedMaster, Of: $"{CalibrationEpochs.SetGroupKey(each.Frame)}|{each.Frame.Meta.Instrument}"))
            .OrderBy(static set => set.Key.IsFinishedMaster).ThenBy(static set => set.Key.Of, StringComparer.Ordinal))
        {
            var meta = set.First().Frame.Meta;
            var members = set.Select(static each => each.File).ToList();
            var temperatures = members.Select(static file => file.SensorTemperatureC).Where(float.IsFinite).Order().ToList();
            var finished = set.Key.IsFinishedMaster;
            var detail = kind switch
            {
                // A flat run is its folder (CLAUDE.md, Deep-Sky Stacking): how many the set was shot in.
                FrameType.Flat => Join(FilterOf(meta), finished ? string.Empty : RunsOf(members)),
                FrameType.Bias => Join(GainOf(meta.Gain)),
                FrameType.Dark => Join(Seconds(meta.ExposureDuration.TotalSeconds),
                    temperatures.Count > 0 ? CaptureWords.Temperature(temperatures[temperatures.Count / 2]) : string.Empty,
                    matchedDarks is not null && members.Any(file => matchedDarks.Contains(file.FullPath)) ? "matched to the lights" : string.Empty),
                _ => Join(Seconds(meta.ExposureDuration.TotalSeconds), GainOf(meta.Gain)),
            };
            groups.Add(new DetectedGroup(groupKind, title, finished ? Join(detail, "finished by another program") : detail, [.. set.Select(static each => each.File)]));
        }
    }

    private static string RunsOf(List<DetectedFile> files)
    {
        var runs = files.Select(static file => Path.GetDirectoryName(file.Place) ?? string.Empty).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return runs == 1 ? "one run" : $"{runs} runs";
    }

    // The files that are comet tracks: any .json under the folder (never under workdir) that reads as one.
    /// <summary>The OBJECT card names a comet, by the designation rule the track request reads it by.</summary>
    internal static bool IsCometObject(string? objectName)
        => !string.IsNullOrWhiteSpace(objectName) && CometDesignation.TryParse(objectName, out _);

    private static ImmutableArray<DetectedFile> TracksIn(string root)
    {
        var tracks = ImmutableArray.CreateBuilder<DetectedFile>();
        var workdirFolder = Path.Combine(root, StackingPipeline.WorkdirName);
        var workdir = workdirFolder + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // The capture's own files, then the track the project holds beside project.json (the one a comet workflow fetched): only the
        // workdir's top level is looked at, never its step store.
        var candidates = FileEnumeration.EnumerateFileStamps(root, [".json"], recursive: true)
            .Where(stamp => !stamp.Path.StartsWith(workdir, comparison))
            .Concat(Directory.Exists(workdirFolder)
                ? FileEnumeration.EnumerateFileStamps(workdirFolder, [".json"], recursive: false)
                : [])
            .OrderBy(static stamp => stamp.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var stamp in candidates)
        {
            if (!CometTrack.TryRead(stamp.Path, out var track, out _))
            {
                continue;
            }

            tracks.Add(new DetectedFile(
                FrameReassignment.PlaceOf(root, stamp.Path) ?? Path.GetFileName(stamp.Path), stamp.Path, FrameType.None, FrameType.None,
                $"comet track of {track.Designation}, {track.Samples.Length} positions from {track.Source}",
                Unsure: false, Reassigned: false, ExposureSeconds: 0, Filter: string.Empty, SensorTemperatureC: float.NaN, Gain: -1, Camera: string.Empty, IsCometTrack: true));
        }

        return tracks.ToImmutable();
    }

    // The kind a file is taken for, and why: the cards, then the folder's name (both as the scan read them), then the pixels.
    private static async Task<(FrameType Kind, string Why, bool Unsure)> KindOfAsync(FrameInfo frame, CaptureDetectionOptions options, CancellationToken cancellationToken)
    {
        if (frame.KindFolder is { } folder)
        {
            return (frame.FrameType, $"no IMAGETYP; folder named {folder}", false);
        }

        if (frame.Meta.IsMaster && frame.FrameType != FrameType.None)
        {
            var what = frame.FrameType switch { FrameType.DarkFlat => "dark flat", var other => NameOf(other).ToLowerInvariant() };
            return (frame.FrameType, $"finished {what} of another program", false);
        }

        if (frame.FrameType != FrameType.None)
        {
            return (frame.FrameType, $"IMAGETYP = {frame.FrameType.ToFITSValue()}", false);
        }

        if (frame.Meta.UnknownFrameType is { } word)
        {
            if (word.Replace(" ", string.Empty).Equals("BadPixelMap", StringComparison.OrdinalIgnoreCase))
            {
                return (FrameType.None, "a bad pixel map of another program: the stack finds the bad pixels itself", false);
            }

            return (FrameType.None, $"IMAGETYP = {word}, which is no kind of frame known here (set it if it is one)", true);
        }

        if (!options.GuessKindFromPixels)
        {
            return (FrameType.None, "no IMAGETYP and no folder name: kind unknown (set it, or ask for its pixels to be read)", true);
        }

        var (kind, why) = await Task.Run(() => KindOfPixels(frame, options.PixelReader), cancellationToken);
        return (kind, why, true);
    }

    // The pixels of a file the cards and the folder leave open: the rule is in the class's remarks.
    private static (FrameType Kind, string Why) KindOfPixels(FrameInfo frame, Func<string, Image?>? reader)
    {
        const string No = "no IMAGETYP";
        var image = ReadPixels(frame.ReadPath, reader);
        if (image is null)
        {
            return (FrameType.Light, $"{No}, no folder name, and the pixels could not be read; taken for a light");
        }

        var histogram = image.Statistics(0, removePedestral: false, pixelStride: 4);
        var bins = histogram.Histogram;
        if (bins.IsDefaultOrEmpty || histogram.Total == 0)
        {
            image.Release();
            return (FrameType.Light, $"{No}, no folder name, and no pixels; taken for a light");
        }

        var fullScale = histogram.RescaledMaxValue
            ?? (frame.Meta.SensorFullScaleAdu is > 0f ? frame.Meta.SensorFullScaleAdu.Value
                : frame.BitDepth switch { BitDepth.Int8 => 255f, BitDepth.Int16 => 65535f, _ => Math.Max(1f, image.MaxValue) });
        fullScale = Math.Max(fullScale, 1f);
        image.Release();
        double Level(int bin) => Math.Clamp(bin / (double)fullScale, 0, 1);
        int Percentile(double share)
        {
            var target = histogram.Total * share;
            long seen = 0;
            for (var bin = 0; bin < bins.Length; bin++)
            {
                seen += bins[bin];
                if (seen >= target)
                {
                    return bin;
                }
            }

            return bins.Length - 1;
        }

        var (low, middle, high) = (Percentile(0.10), Percentile(0.50), Percentile(0.90));
        var level = Level(middle);
        var even = level is >= FlatLevelLow and <= FlatLevelHigh && high > 0 && low / (double)high >= EvenFieldRatio;
        var mad = Math.Max(1.0, histogram.MAD ?? 1.0);
        var brightFrom = (int)Math.Min(bins.Length, middle + (StarSigmas * mad) + 1);
        long bright = 0;
        for (var bin = brightFrom; bin < bins.Length; bin++)
        {
            bright += bins[bin];
        }

        var withStars = bright / (double)histogram.Total > StarShare;
        var percent = $"{Math.Round(level * 100):0} %";
        if (frame.Meta.ExposureDuration.TotalSeconds <= 0.001 && level < 0.2 && !withStars)
        {
            return (FrameType.Bias, $"{No}; no exposure and near black ({percent} of full scale)");
        }

        if (even && !withStars)
        {
            return (FrameType.Flat, $"{No}; even field at {percent} of full scale");
        }

        if (withStars)
        {
            return (FrameType.Light, $"{No}; stars in the field");
        }

        return level < NearBlack
            ? (FrameType.Dark, $"{No}; no stars and near black ({percent} of full scale)")
            : (FrameType.Light, $"{No}; an uneven field with no stars found ({percent} of full scale)");
    }

    private static Image? ReadPixels(string path, Func<string, Image?>? reader)
        => reader is not null ? reader(path) : Image.TryReadFitsFile(path, out var image, out _, pooled: true) ? image : null;

    // Grades the lights of each light group (LightGroupKey, the groups DetectAsync builds) evenly through that group's run, at most
    // maxGraded of each: a grade is read against the graded lights of its own group (LightGrading.Verdict), so a group of another
    // exposure or gain never sets its baselines, and a small group is sampled as well as a large one. Returned by place; a light that
    // could not be graded is left out.
    private static async Task<Dictionary<string, DetectedGrade>> GradeAsync(List<(FrameInfo Frame, DetectedFile File)> lights, int maxGraded, Func<string, Image?>? reader, CancellationToken cancellationToken)
    {
        var graded = new List<(string Group, string Place, LightGrade Grade)>();
        if (maxGraded <= 0 || lights.Count == 0)
        {
            return [];
        }

        foreach (var group in lights.GroupBy(static each => LightGroupKey(each.Frame), StringComparer.Ordinal))
        {
            var members = group.ToList();
            foreach (var i in SampledIndices(members.Count, maxGraded))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (frame, file) = members[i];
                if (await GradeOneAsync(frame.ReadPath, reader, cancellationToken) is { } grade)
                {
                    graded.Add((group.Key, file.Place, grade));
                }
            }
        }

        return VerdictsByGroup(graded);
    }

    // One light: its pixels are read, its stars found and its grade taken, and the image is handed back at once, so a run holds as many
    // frames as it has workers and no more. Null where the file cannot be read or holds too little to grade.
    private static async Task<LightGrade?> GradeOneAsync(string path, Func<string, Image?>? reader, CancellationToken cancellationToken)
    {
        var image = ReadPixels(path, reader);
        if (image is null)
        {
            return null;
        }

        try
        {
            var stars = await image.FindStarsAsync(0, snrMin: 10f, cancellationToken: cancellationToken);
            return LightGrading.Grade(image, stars);
        }
        finally
        {
            image.Release();
        }
    }

    /// <summary>
    /// Grades every light of <paramref name="capture"/> (the workbench's frame group panel does this in the background, once its group is
    /// shown): bounded-parallel, each frame read, graded and released in turn, and each judged by <see cref="LightGrading.Verdict"/>
    /// against the graded lights of its own group, the one judge. <see cref="CaptureGradingOptions.Progress"/> hears each few frames
    /// and at the end, with the verdicts so far by place.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, DetectedGrade>> GradeAsync(DetectedCapture capture, CaptureGradingOptions? options = null, CancellationToken cancellationToken = default)
        => VerdictsByGroup(await GradeEachAsync(capture, options, cancellationToken));

    /// <summary>
    /// The same grading run as <see cref="GradeAsync(DetectedCapture, CaptureGradingOptions?, CancellationToken)"/>, answering each graded light's
    /// whole <see cref="LightGrade"/> (its frame metrics and sky level among them) by place, so an inspection (<see cref="LightInspection"/>)
    /// reads the numbers the grading already found and never reads a frame's pixels a second time. A light that could not be graded is left out.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, LightGrade>> ReadGradesAsync(DetectedCapture capture, CaptureGradingOptions? options = null, CancellationToken cancellationToken = default)
    {
        var graded = await GradeEachAsync(capture, options, cancellationToken);
        var byPlace = new Dictionary<string, LightGrade>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, place, grade) in graded)
        {
            byPlace[place] = grade;
        }

        return byPlace;
    }

    /// <summary>
    /// One grading run answering both: each light's verdict (<see cref="GradeAsync(DetectedCapture, CaptureGradingOptions?, CancellationToken)"/>)
    /// and its whole reading (<see cref="ReadGradesAsync"/>), by place. The window grades once with this and hands the readings to Inspect, so a
    /// look at the lights or a reject never reads a frame's pixels again.
    /// </summary>
    public static async Task<CaptureGrading> GradeWithReadingsAsync(DetectedCapture capture, CaptureGradingOptions? options = null, CancellationToken cancellationToken = default)
    {
        var graded = await GradeEachAsync(capture, options, cancellationToken);
        return new CaptureGrading(
            VerdictsByGroup(graded),
            graded.ToImmutableDictionary(static each => each.Place, static each => each.Grade, StringComparer.OrdinalIgnoreCase));
    }

    private static async Task<(string Group, string Place, LightGrade Grade)[]> GradeEachAsync(DetectedCapture capture, CaptureGradingOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(capture);
        options ??= new CaptureGradingOptions();
        var work = capture.Groups
            .Where(static group => group.Kind == DetectedGroupKind.Lights)
            .SelectMany((group, index) => group.Files.Select(file => (Group: $"{index}|{group.Slug}", file.Place, file.FullPath)))
            .ToList();
        var graded = new System.Collections.Concurrent.ConcurrentBag<(string Group, string Place, LightGrade Grade)>();
        var done = 0;
        var step = Math.Max(1, work.Count / 20);
        await Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.MaxParallel), CancellationToken = cancellationToken }, async (item, ct) =>
        {
            if (await GradeOneAsync(item.FullPath, options.PixelReader, ct) is { } grade)
            {
                graded.Add((item.Group, item.Place, grade));
            }

            var now = Interlocked.Increment(ref done);
            if (options.Progress is { } progress && (now % step == 0 || now == work.Count))
            {
                progress.Report(new CaptureGradeProgress(now, work.Count, VerdictsByGroup(graded.ToArray())));
            }
        });
        return graded.ToArray();
    }

    /// <summary>The indices of at most <paramref name="max"/> of <paramref name="count"/> items, evenly through them, the first always among them.</summary>
    internal static IEnumerable<int> SampledIndices(int count, int max)
    {
        if (max <= 0)
        {
            yield break;
        }

        var step = Math.Max(1, (int)Math.Ceiling(count / (double)max));
        for (var i = 0; i < count; i += step)
        {
            yield return i;
        }
    }

    /// <summary>
    /// The verdict of each graded light, read against the graded lights of its own group only (<see cref="LightGrading.Verdict"/>):
    /// <paramref name="graded"/> names each light's group and place. Returned by place.
    /// </summary>
    internal static Dictionary<string, DetectedGrade> VerdictsByGroup(IEnumerable<(string Group, string Place, LightGrade Grade)> graded)
    {
        var answers = new Dictionary<string, DetectedGrade>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in graded.GroupBy(static each => each.Group, StringComparer.Ordinal))
        {
            var grades = group.ToImmutableDictionary(static each => each.Place, static each => each.Grade, StringComparer.OrdinalIgnoreCase);
            foreach (var (place, grade) in grades)
            {
                var verdict = LightGrading.Verdict(grades, grade, selfFit: false);
                answers[place] = new DetectedGrade(verdict.Shown, verdict.Causes);
            }
        }

        return answers;
    }
}
