using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>Where an inspection's numbers come from (#1644).</summary>
public enum InspectionBasis
{
    /// <summary>Before a stack: each light's numbers are the grading's, and the lines are drawn over the graded lights alone, as the
    /// stack's gate would draw them over the lights that register. A light not yet graded reads unmeasured.</summary>
    BeforeStacking,

    /// <summary>After a stack: each light's numbers, the lines and the fate are what the stack recorded in its manifest.</summary>
    AfterStacking,
}

/// <summary>What the person said of a light (the stack step's <see cref="StackSettings.Reject"/> and <see cref="StackSettings.Keep"/>).</summary>
public enum HandState
{
    /// <summary>Nothing said: the gate decides.</summary>
    None,

    /// <summary>Left out by hand.</summary>
    Rejected,

    /// <summary>Kept by hand: the gate and the cloud judge never leave it out.</summary>
    Kept,
}

/// <summary>What an inspection says becomes of a light.</summary>
public enum InspectedOutcome
{
    /// <summary>Not measured (not yet graded, or no numbers recorded): never read as good.</summary>
    Unmeasured,

    /// <summary>In the stack.</summary>
    Stacked,

    /// <summary>Left out by the quality gate (<see cref="InspectedLight.GateReasons"/> says why).</summary>
    LeftOutByGate,

    /// <summary>Left out by hand.</summary>
    LeftOutByHand,

    /// <summary>In the stack although the gate would have left it out: the person kept it.</summary>
    KeptByHand,

    /// <summary>Left out by something else (cloud or twilight, too few stars to register, no fit to the reference).</summary>
    LeftOutOtherwise,

    /// <summary>
    /// Left out with the whole of its group, which is under <see cref="StackCalibration.MinSubGroupFrames"/> lights: the stack stacks no group that
    /// small (its own plan, <see cref="StackCalibration.PlanLightGroups"/>, as Calibrate's inspection says), and no keep puts it in.
    /// </summary>
    GroupTooSmall,

    /// <summary>
    /// Left out with the whole of its group, which the stack's group include or exclude filter (<see cref="StackSettings"/>) does not take: no keep
    /// puts it in.
    /// </summary>
    GroupFilteredOut,
}

/// <summary>
/// One light of an inspection: what was measured on it, the guiding of its own exposure, its grade, and what the gate and the person said.
/// A value not known is NaN (a number), null (guiding) or <see cref="Measured"/> false, never zero.
/// </summary>
/// <param name="Place">The light's place inside the capture folder.</param>
/// <param name="Measured">The light's metrics are known.</param>
/// <param name="Hfd">The median half-flux diameter, pixels.</param>
/// <param name="Fwhm">The median full width at half maximum, pixels.</param>
/// <param name="Ellipticity">The median ellipticity, 0 round.</param>
/// <param name="Stars">The stars found; 0 where not measured.</param>
/// <param name="Background">The star-masked sky level in the frame's counts.</param>
/// <param name="Guiding">The guiding of this light's own exposure; null where its cards state none.</param>
/// <param name="GradeShare">The grade's share in [0, 1] as the file list shows it; NaN where not graded.</param>
/// <param name="GradeCauses">What the grade found wrong.</param>
/// <param name="GateReasons">What the gate's lines say of this light; <see cref="FrameRejectReason.Kept"/> where it passes or the gate drew none.</param>
/// <param name="Fate">What the stack decided; null before a stack, and for a light the stack never saw.</param>
/// <param name="Hand">What the person said.</param>
/// <param name="Outcome">What becomes of the light (before) or became of it (after).</param>
public sealed record InspectedLight(
    string Place,
    bool Measured,
    float Hfd,
    float Fwhm,
    float Ellipticity,
    int Stars,
    float Background,
    GuidingStats? Guiding,
    float GradeShare,
    GradeCause GradeCauses,
    FrameRejectReason GateReasons,
    FrameFate? Fate,
    HandState Hand,
    InspectedOutcome Outcome)
{
    /// <summary>Why a light of a group too small to stack is left out, in the words Calibrate's inspection says it of the group.</summary>
    public static readonly string GroupTooSmallWords = $"a group needs {StackCalibration.MinSubGroupFrames} or more lights";

    /// <summary>Why a light of a group the stack's group filter leaves out is left out.</summary>
    public const string GroupFilteredOutWords = "the group is left out by the stack's group filter";

    /// <summary>Reject can act on this light: it is not already left out by hand.</summary>
    public bool CanReject => Hand != HandState.Rejected;

    /// <summary>
    /// Restore can act on this light: one left out by hand, or one the gate or the cloud judge left out, which a keep overrules. A light left
    /// out for too few stars or for no fit to the reference is not offered: no keep puts it in the stack (the stack's keep needs stars).
    /// </summary>
    public bool CanRestore => Hand == HandState.Rejected
        || (Hand == HandState.None && (Outcome == InspectedOutcome.LeftOutByGate || Fate == FrameFate.SkippedCloud));

    /// <summary>
    /// The light is (or, after the stack runs again, will be) left out, as <see cref="OutcomeWords"/> says: by hand, by the gate, or by the stack
    /// where no keep reaches. A light put back, stacked or not measured is not.
    /// </summary>
    public bool IsLeftOut => Hand switch
    {
        HandState.Rejected => true,
        HandState.Kept => LeftOutPastAKeep,
        _ => Outcome is InspectedOutcome.LeftOutByGate or InspectedOutcome.LeftOutOtherwise or InspectedOutcome.GroupTooSmall or InspectedOutcome.GroupFilteredOut,
    };

    // What a keep cannot overrule: a fate the stack decides before the gate, no stars found before a stack, or a group too small to stack.
    private bool LeftOutPastAKeep => (Outcome == InspectedOutcome.LeftOutOtherwise && Fate != FrameFate.SkippedCloud) || Outcome is InspectedOutcome.GroupTooSmall or InspectedOutcome.GroupFilteredOut;

    /// <summary>
    /// What becomes of the light, in words that say who decided: the person's word first, unless the stack left the light out where no word
    /// of theirs reaches (<c>kept by you, but left out: too few stars</c>).
    /// </summary>
    public string OutcomeWords => Hand switch
    {
        HandState.Rejected => "left out " + ByYou,
        HandState.Kept when LeftOutPastAKeep => "kept by you, but left out: " + LeftOutWords,
        HandState.Kept => "put back by you",
        _ => Outcome switch
        {
            InspectedOutcome.Unmeasured => "not measured",
            // Before any stack ran (no fate yet) the light is kept for the stack, not stacked.
            InspectedOutcome.Stacked => Fate is null ? "kept" : "stacked",
            InspectedOutcome.LeftOutByGate => "left out " + ByTheQualityCut,
            // The stack left it out by hand and the person has since taken that back: the next stack takes it.
            InspectedOutcome.LeftOutByHand or InspectedOutcome.KeptByHand => "put back by you",
            _ => "left out: " + LeftOutWords,
        },
    };

    /// <summary>
    /// Why the light is left out, for a list that says already that it is: <c>by you</c>, <c>by the quality cut</c>, <c>cloud or twilight</c>.
    /// Null for a light that is not left out (<see cref="IsLeftOut"/>). The same words as <see cref="OutcomeWords"/>.
    /// </summary>
    public string? LeftOutWhy => !IsLeftOut ? null : Hand switch
    {
        HandState.Rejected => ByYou,
        HandState.Kept => LeftOutWords + ", though you kept it",
        _ => Outcome == InspectedOutcome.LeftOutByGate ? ByTheQualityCut : LeftOutWords,
    };

    private const string ByYou = "by you";

    private const string ByTheQualityCut = "by the quality cut";

    private string LeftOutWords => Outcome == InspectedOutcome.GroupTooSmall ? GroupTooSmallWords : Outcome == InspectedOutcome.GroupFilteredOut ? GroupFilteredOutWords : Fate switch
    {
        FrameFate.SkippedTooFewStars => "too few stars",
        FrameFate.SkippedNoQuadFit => "no fit to the reference",
        FrameFate.SkippedTooLittleInCommon => "too little sky in common with the reference",
        FrameFate.SkippedStarsTwice => "every star twice, the telescope moved",
        FrameFate.SkippedAloneInItsPanel => "the only light of its panel",
        FrameFate.SkippedCloud => "cloud or twilight",
        null => "no stars found",
        { } other => other.ToString(),
    };
}

/// <summary>The inspection of one light group: a row for each light and the lines the gate drew.</summary>
/// <param name="Heading">The group as one line (<see cref="DetectedGroup.Heading"/>).</param>
/// <param name="Slug">The group's name as the stack names its results.</param>
/// <param name="Basis">Where the numbers come from.</param>
/// <param name="Rows">A row for each light, in the order of its place.</param>
/// <param name="Limits">The lines the gate drew over the group; <see cref="FrameGateLimits.None"/> where it drew none.</param>
/// <param name="FloorTriggered">The gate's keep floor engaged.</param>
public sealed record LightInspection(string Heading, string Slug, InspectionBasis Basis, ImmutableArray<InspectedLight> Rows, FrameGateLimits Limits, bool FloorTriggered)
{
    /// <summary>
    /// Each light of <paramref name="group"/> as the grading read it (<see cref="CaptureDetection.ReadGradesAsync"/>), with the lines
    /// <see cref="FrameQualityFilter.Filter"/> draws over the graded lights, the stack's own routine, at the gate's sigma and the guiding
    /// of each light's own exposure. A light the grading did not reach reads unmeasured. A light left out by hand sets no line, as in the stack.
    /// </summary>
    /// <param name="group">A lights group of a detection.</param>
    /// <param name="grades">What the grading read, by place.</param>
    /// <param name="settings">The stack step's settings: the gate's sigma, the hand lists.</param>
    /// <param name="tooSmall">The places of the lights the stack's plan leaves out with a group under <see cref="StackCalibration.MinSubGroupFrames"/>
    /// lights (<see cref="StackCalibration.PlanLightGroups"/>); each reads <see cref="InspectedOutcome.GroupTooSmall"/>. Null where none is.</param>
    /// <param name="filteredOut">The places of the lights the plan leaves out by the group include or exclude filter; each reads <see cref="InspectedOutcome.GroupFilteredOut"/>. Null where none is.</param>
    /// <param name="graded">The verdicts of the Grade step before the stack (#2649), which decide what the stack leaves out: where given, each light's
    /// reasons, what it was left out for (cloud too) and the group's lines are the grade's, never drawn again from the stack's sigma, so the panel says
    /// what the stack will do. A hand reject or keep shows on its row and moves no line, as it moves none in the stack. Null where no grade went before.</param>
    public static LightInspection Before(DetectedGroup group, IReadOnlyDictionary<string, LightGrade> grades, StackSettings settings, IReadOnlySet<string>? tooSmall = null,
        IReadOnlySet<string>? filteredOut = null, GradeVerdicts? graded = null)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(grades);
        ArgumentNullException.ThrowIfNull(settings);
        var rejected = PlacesOf(settings.Reject);
        var kept = PlacesOf(settings.Keep);
        var files = group.Files.OrderBy(static file => file.Place, StringComparer.OrdinalIgnoreCase).ToList();
        // Too small to stack or filtered out of the stack: either way the stack never takes the light, whatever is said of it.
        bool Small(string place) => (tooSmall is not null && tooSmall.Contains(place)) || (filteredOut is not null && filteredOut.Contains(place));
        InspectedOutcome Unstacked(string place) => filteredOut is not null && filteredOut.Contains(place) ? InspectedOutcome.GroupFilteredOut : InspectedOutcome.GroupTooSmall;

        // The lines are drawn over the lights that are graded, not left out by hand and in a group the stack stacks: the stack's gate sees those.
        var judged = files.Where(file => grades.ContainsKey(file.Place) && !rejected.Contains(file.Place) && !Small(file.Place)).ToList();
        var verdicts = CaptureDetection.VerdictsByGroup(files.Where(file => grades.ContainsKey(file.Place)).Select(file => ("group", file.Place, grades[file.Place])));
        // Of a mosaic each light is held against those of its panel, and which one that is only its stars say, which are not read here: no lines are drawn, and a Grade step or the stack says who goes.
        var result = graded is not null || judged.Count == 0 || settings.QualityRejectSigma <= 0f || settings.Mosaic
            ? default(FrameQualityFilterResult?)
            : FrameQualityFilter.Filter(
                [.. judged.Select(file => grades[file.Place].Metrics)], settings.QualityRejectSigma,
                guiding: [.. judged.Select(static file => file.Guiding)]);
        var reasonOf = new Dictionary<string, FrameRejectReason>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < judged.Count; i++)
        {
            reasonOf[judged[i].Place] = result?.Reasons[i] ?? FrameRejectReason.Kept;
        }

        // The grade decides (#2649): its reasons for every light it judged, and what it left out for cloud, in place of a gate drawn here.
        var leftOutOf = new Dictionary<string, GradedOut>(StringComparer.OrdinalIgnoreCase);
        if (graded is not null)
        {
            foreach (var file in files)
            {
                if (graded.Lights.TryGetValue(FrameReassignment.Normalise(file.Place), out var light))
                {
                    reasonOf[file.Place] = light.Gate;
                    if (light.LeftOut is { } why)
                    {
                        leftOutOf[file.Place] = why;
                    }
                }
            }
        }

        var gradeLimits = graded is not null && graded.Limits.TryGetValue(group.Slug, out var drawnByGrade) ? drawnByGrade : null;

        var rows = ImmutableArray.CreateBuilder<InspectedLight>(files.Count);
        foreach (var file in files)
        {
            var hand = HandOf(file.Place, rejected, kept);
            if (!grades.TryGetValue(file.Place, out var grade))
            {
                rows.Add(new InspectedLight(file.Place, false, float.NaN, float.NaN, float.NaN, 0, float.NaN, file.Guiding, float.NaN, GradeCause.None,
                    FrameRejectReason.Kept, null, hand,
                    hand == HandState.Rejected ? InspectedOutcome.LeftOutByHand : Small(file.Place) ? Unstacked(file.Place) : InspectedOutcome.Unmeasured));
                continue;
            }

            var reasons = reasonOf.GetValueOrDefault(file.Place);
            var verdict = verdicts.GetValueOrDefault(file.Place);
            // A light with no stars is left out by registration before the gate draws, and no keep puts it in (the stack's keep needs stars).
            // A group too small to stack is left out whole, before anything is measured, and no keep puts it in.
            // The grade left it out for cloud or twilight: the stack leaves it out with that fate, and a keep by hand puts it back.
            var cloud = leftOutOf.TryGetValue(file.Place, out var why) && why.Cause == GradedOutCause.Cloud;
            var outcome = hand == HandState.Rejected ? InspectedOutcome.LeftOutByHand
                : Small(file.Place) ? Unstacked(file.Place)
                : grade.Metrics.StarCount <= 0 ? InspectedOutcome.LeftOutOtherwise
                : cloud ? hand == HandState.Kept ? InspectedOutcome.KeptByHand : InspectedOutcome.LeftOutOtherwise
                : reasons == FrameRejectReason.Kept ? InspectedOutcome.Stacked
                : hand == HandState.Kept ? InspectedOutcome.KeptByHand
                : InspectedOutcome.LeftOutByGate;
            rows.Add(new InspectedLight(file.Place, true, grade.Metrics.MedianHfd, grade.Metrics.MedianFwhm, grade.Metrics.MedianEllipticity, grade.Metrics.StarCount,
                grade.SkyLevel, file.Guiding, verdict.Share, verdict.Causes, reasons, cloud ? FrameFate.SkippedCloud : null, hand, outcome));
        }

        return new LightInspection(group.Heading, group.Slug, InspectionBasis.BeforeStacking, rows.ToImmutable(),
            gradeLimits?.ToLimits() ?? result?.Limits ?? FrameGateLimits.None, gradeLimits?.FloorTriggered ?? result?.FloorTriggered ?? false);
    }

    /// <summary>
    /// Each light of <paramref name="group"/> as <paramref name="manifest"/> recorded it: the metrics, the guiding, the reasons the gate named,
    /// the fate, and the lines the stack's gate drew. Nothing is measured again. A light of the group the manifest does not list reads unmeasured;
    /// a manifest written before these fields existed lists its lights' fates alone, so each reads unmeasured but for its fate.
    /// </summary>
    /// <param name="group">A lights group of a detection.</param>
    /// <param name="capture">The capture folder, which the manifest's paths are placed inside.</param>
    /// <param name="manifest">The group's manifest.</param>
    /// <param name="settings">The stack step's settings now, whose hand lists the rows show.</param>
    /// <param name="verdicts">The grading's verdicts by place where it was run, for the grade column; none otherwise.</param>
    public static LightInspection After(DetectedGroup group, string capture, StackManifest manifest, StackSettings settings, IReadOnlyDictionary<string, DetectedGrade>? verdicts = null)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(settings);
        var rejected = PlacesOf(settings.Reject);
        var kept = PlacesOf(settings.Keep);
        var recorded = new Dictionary<string, ManifestFrame>(StringComparer.OrdinalIgnoreCase);
        foreach (var frame in manifest.Frames)
        {
            recorded[FrameReassignment.PlaceOf(capture, frame.Path) ?? Path.GetFileName(frame.Path)] = frame;
        }

        var files = group.Files.ToDictionary(static file => file.Place, StringComparer.OrdinalIgnoreCase);
        var rows = ImmutableArray.CreateBuilder<InspectedLight>();
        foreach (var place in files.Keys.Concat(recorded.Keys.Where(place => !files.ContainsKey(place))).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static place => place, StringComparer.OrdinalIgnoreCase))
        {
            var hand = HandOf(place, rejected, kept);
            var verdict = verdicts is not null && verdicts.TryGetValue(place, out var shown) ? shown : (DetectedGrade?)null;
            if (!recorded.TryGetValue(place, out var frame))
            {
                rows.Add(new InspectedLight(place, false, float.NaN, float.NaN, float.NaN, 0, float.NaN, files.GetValueOrDefault(place)?.Guiding,
                    verdict?.Share ?? float.NaN, verdict?.Causes ?? GradeCause.None, FrameRejectReason.Kept, null, hand, InspectedOutcome.Unmeasured));
                continue;
            }

            var reasons = Enum.TryParse<FrameRejectReason>(frame.RejectReasons, out var read) ? read : FrameRejectReason.Kept;
            var guiding = frame.Guiding is { } g ? new GuidingStats(g.RmsTotal, float.NaN, float.NaN, g.Peak, g.Samples) : files.GetValueOrDefault(place)?.Guiding;
            var outcome = frame.Fate switch
            {
                FrameFate.SkippedHandReject => InspectedOutcome.LeftOutByHand,
                FrameFate.SkippedQualityReject => InspectedOutcome.LeftOutByGate,
                FrameFate.Matched when reasons != FrameRejectReason.Kept => InspectedOutcome.KeptByHand,
                FrameFate.Matched => InspectedOutcome.Stacked,
                _ => InspectedOutcome.LeftOutOtherwise,
            };
            var metrics = frame.Metrics;
            rows.Add(new InspectedLight(place, metrics is not null,
                metrics?.Hfd ?? float.NaN, metrics?.Fwhm ?? float.NaN, metrics?.Ellipticity ?? float.NaN, metrics?.Stars ?? 0, frame.Background,
                guiding, verdict?.Share ?? float.NaN, verdict?.Causes ?? GradeCause.None, reasons, frame.Fate, hand, outcome));
        }

        return new LightInspection(group.Heading, group.Slug, InspectionBasis.AfterStacking, rows.ToImmutable(),
            manifest.GateLimits?.ToLimits() ?? FrameGateLimits.None, manifest.GateLimits?.FloorTriggered ?? false);
    }

    private static HashSet<string> PlacesOf(ImmutableArray<string> places)
        => new(places.IsDefaultOrEmpty ? [] : places.Select(FrameReassignment.Normalise), StringComparer.OrdinalIgnoreCase);

    private static HandState HandOf(string place, HashSet<string> rejected, HashSet<string> kept)
        => rejected.Contains(place) ? HandState.Rejected : kept.Contains(place) ? HandState.Kept : HandState.None;

    /// <summary>
    /// The inspection as a plain table, one line for the group, one for each gate line and one for each light: the form
    /// <c>workbench inspect</c> prints. A value not known prints as <c>-</c>, and a light not measured says so.
    /// </summary>
    public IEnumerable<string> Describe()
    {
        var basis = Basis == InspectionBasis.BeforeStacking ? "before stacking, from the grading" : "after stacking, as the stack recorded it";
        yield return $"{Heading}: {Rows.Length} light(s), {basis}";
        if (Limits.Drawn)
        {
            var guide = Limits.GuidingDrawn ? string.Create(CultureInfo.InvariantCulture, $", {(Limits.GuidingIsPeak ? "guide peak" : "guide RMS")} over {Limits.GuidingAbove:0.00} arcsec") : string.Empty;
            yield return string.Create(CultureInfo.InvariantCulture,
                $"  gate: HFD over {Limits.HfdAbove:0.00} px, ellipticity over {Limits.EllipticityAbove:0.000}, under {Limits.StarsBelow:0} stars{guide}{(FloorTriggered ? "; keep floor engaged" : string.Empty)}");
        }
        else
        {
            yield return "  gate: no lines drawn (too few measured lights, or the gate is off)";
        }

        yield return "  place | HFD | FWHM | ell | stars | sky | guide | grade | gate | hand | outcome";
        foreach (var row in Rows)
        {
            yield return "  " + string.Join(" | ", row.Place, Number(row.Hfd, "0.00"), Number(row.Fwhm, "0.00"), Number(row.Ellipticity, "0.000"),
                row.Measured ? row.Stars.ToString(CultureInfo.InvariantCulture) : "-", Number(row.Background, "0"), GuidingText(row.Guiding),
                float.IsFinite(row.GradeShare) ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(row.GradeShare * 100):0} %") : "-",
                row.GateReasons == FrameRejectReason.Kept ? "-" : row.GateReasons.ToString(), HandWords(row.Hand), row.OutcomeWords);
        }
    }

    private static string Number(float value, string format) => float.IsFinite(value) ? value.ToString(format, CultureInfo.InvariantCulture) : "-";

    private static string GuidingText(GuidingStats? guiding)
        => guiding is { } g ? (float.IsFinite(g.Peak) ? $"peak {g.Peak.ToString("0.00", CultureInfo.InvariantCulture)}" : float.IsFinite(g.RmsTotal) ? $"rms {g.RmsTotal.ToString("0.00", CultureInfo.InvariantCulture)}" : "unknown") : "unknown";

    private static string HandWords(HandState hand) => hand switch { HandState.Rejected => "rejected", HandState.Kept => "kept", _ => "-" };
}

/// <summary>The inspection of a project's capture, or why none was made.</summary>
/// <param name="Groups">The inspection of each lights group asked for.</param>
/// <param name="Refusal">Why not, in words; null when it was made.</param>
public readonly record struct InspectResult(ImmutableArray<LightInspection> Groups, string? Refusal);

/// <summary>
/// Inspect, headless (#1644): every light of a capture with its metrics, its guiding, its grade, the gate's lines and what becomes of it, from
/// the grading before a stack and from the stack's manifest after one. The window and <c>workbench inspect</c> call this and show what it answers.
/// </summary>
public static class LightInspector
{
    /// <summary>
    /// Inspects the lights groups of the capture the project in <paramref name="projectFolder"/> stacks. The stack's own settings (its gate's sigma, its
    /// reassignments, its hand lists) are read from the project. A group the stack has run (its step's result is in the store) reads from the
    /// manifest it recorded, never the grading; any other reads from the grading, which runs only where <paramref name="grade"/> asks (it finds the
    /// stars of every light, a second or so a frame) and otherwise leaves each light unmeasured.
    /// </summary>
    /// <param name="projectFolder">The project's folder.</param>
    /// <param name="runner">The runner, which says which step results are in the store.</param>
    /// <param name="group">Only the groups whose name holds this; null for every lights group.</param>
    /// <param name="grade">Grade the lights of a group the stack has not run, where <paramref name="readings"/> does not hold them.</param>
    /// <param name="readings">What a grading run already read of the lights (<see cref="CaptureDetection.GradeWithReadingsAsync"/>), by place: the
    /// window hands its own, so a look or a hand edit draws the lines again without reading a pixel. Null reads none.</param>
    /// <param name="gradingOptions">How a grading run here reads (tests count its reads); null for the defaults.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public static async Task<InspectResult> InspectAsync(string projectFolder, WorkbenchRunner runner, string? group, bool grade,
        IReadOnlyDictionary<string, LightGrade>? readings = null, CaptureGradingOptions? gradingOptions = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runner);
        var (project, unreadable) = await WorkbenchProjectFile.ReadAsync(projectFolder, cancellationToken);
        if (project is null)
        {
            return new([], unreadable ?? $"{projectFolder} holds no project");
        }

        // The one rule for which stack edit is read (ProjectStackEdits), as Calibrate and the hand edits take it.
        if (ProjectStackEdits.Of(project, projectFolder) is not { } stack)
        {
            return new([], $"{projectFolder} has no image that stacks a capture");
        }

        var (image, edit, frames) = (stack.Image, stack.Edit, stack.Frames);
        if (!Directory.Exists(frames))
        {
            return new([], $"the capture folder {frames} does not exist");
        }

        // A Grade step before the stack decides the cut and the cloud choice (#2649): where its finding cannot be read below, the lines are
        // drawn with what is set on Grade, the one place the panel offers them.
        var settings = stack.GradeBefore() is { } gradeSettings
            ? stack.Settings with { QualityRejectSigma = gradeSettings.QualityRejectSigma, RejectCloud = gradeSettings.RejectCloud }
            : stack.Settings;
        var capture = await CaptureDetection.DetectAsync(frames, new CaptureDetectionOptions { Reassigned = settings.Reassign }, cancellationToken);
        var lights = capture.Groups.Where(each => each.Kind == DetectedGroupKind.Lights
            && (string.IsNullOrEmpty(group) || each.Heading.Contains(group, StringComparison.OrdinalIgnoreCase) || each.Slug.Contains(group, StringComparison.OrdinalIgnoreCase))).ToList();
        if (lights.Count == 0)
        {
            return new([], string.IsNullOrEmpty(group) ? $"{frames} holds no lights" : $"{frames} holds no group of lights called {group}");
        }

        // The stack's result in the store, where it has run.
        var manifests = new Dictionary<string, StackManifest>(StringComparer.Ordinal);
        var report = await runner.StatusAsync(projectFolder, new WorkbenchRunOptions { Image = image.Name }, cancellationToken);
        var step = report.Images.FirstOrDefault(each => each.Name == image.Name)?.Steps.FirstOrDefault(each => each.Operation == edit.Operation);
        if (step is { State: StepState.Kept or StepState.Ran } && step.Key.Length > 0)
        {
            var store = await StepStore.OpenAsync(Path.Combine(projectFolder, StepStore.FolderName), cancellationToken);
            foreach (var each in lights.Where(each => step.Results.Contains(each.Slug, StringComparer.Ordinal)))
            {
                if (store.Find(StepKey.OfResult(step.Key, each.Slug)) is { } master
                    && await StackManifest.TryReadAsync(StackManifest.PathFor(master), cancellationToken) is { } manifest)
                {
                    manifests[each.Slug] = manifest;
                }
            }
        }

        var before = lights.Where(each => !manifests.ContainsKey(each.Slug)).ToList();
        // The readings handed in first: the window graded these lights already. Only a light they do not hold is graded here, and only when asked.
        var grades = new Dictionary<string, LightGrade>(readings ?? new Dictionary<string, LightGrade>(), StringComparer.OrdinalIgnoreCase);
        // A Grade step before the stack in the same image decides what the stack leaves out (#2649): its finding's verdicts and lines are what the
        // panel shows before the stack, and its numbers stand in for a light the readings do not hold.
        GradeVerdicts? graded = null;
        var gradeStep = report.Images.FirstOrDefault(each => each.Name == image.Name)?.Steps
            .LastOrDefault(each => each.Operation == GradeOperation.Id && (step is null || each.Index < step.Index));
        if (gradeStep is { State: StepState.Kept or StepState.Ran, Output: { } findingPath } && GradeFinding.Read(findingPath) is { } finding)
        {
            graded = finding.ToVerdicts();
            foreach (var (place, read) in finding.GradesByPlace())
            {
                grades.TryAdd(place, read);
            }
        }

        var ungraded = before.Select(each => each with { Files = [.. each.Files.Where(file => !grades.ContainsKey(file.Place))] }).Where(static each => each.Files.Length > 0).ToList();
        if (grade && ungraded.Count > 0)
        {
            foreach (var (place, read) in await CaptureDetection.ReadGradesAsync(capture with { Groups = [.. ungraded] }, gradingOptions, cancellationToken))
            {
                grades[place] = read;
            }
        }

        // The stack stacks no group under StackCalibration.MinSubGroupFrames lights. Its own plan says which lights those are, over the header
        // scan the stack and Calibrate's inspection read, so they read so here and never "stacked".
        var (tooSmall, filteredOut) = before.Count == 0 ? (null, null) : await UnstackedPlacesAsync(capture, frames, settings, cancellationToken);
        var inspected = ImmutableArray.CreateBuilder<LightInspection>(lights.Count);
        foreach (var each in lights)
        {
            inspected.Add(manifests.TryGetValue(each.Slug, out var manifest)
                ? LightInspection.After(each, frames, manifest, settings)
                : LightInspection.Before(each, grades, settings, tooSmall, filteredOut, graded));
        }

        return new InspectResult(inspected.ToImmutable(), null);
    }

    // The places of the lights the stack's plan (StackCalibration.PlanLightGroups) leaves out: with a group too small to stack, and by the group filter.
    // The lights are the detection's own scan, handed on; the headers are read again only where the stack's options take a scan the detection did not
    // make (integrations, suspected cloud), or the capture carries none.
    private static async Task<(HashSet<string> TooSmall, HashSet<string> FilteredOut)> UnstackedPlacesAsync(DetectedCapture capture, string frames, StackSettings settings,
        CancellationToken cancellationToken)
    {
        var options = StackOperation.OptionsOf(settings, frames, string.Empty);
        ImmutableArray<FrameInfo> lights;
        if (!capture.LightFrames.IsDefault && !options.IncludeIntegrations && !options.IncludeSuspectedCloud)
        {
            lights = capture.LightFrames;
        }
        else
        {
            var scan = await StackingPipeline.ScanFramesAsync(frames, outputDir: null, options.IncludeIntegrations, options.IncludeSuspectedCloud, options.Reassigned, cancellationToken);
            lights = [.. scan.Frames.Where(static frame => frame.FrameType == FrameType.Light)];
        }

        string PlaceOf(FrameInfo frame) => FrameReassignment.PlaceOf(frames, frame.Path) ?? Path.GetFileName(frame.Path);
        var plan = StackCalibration.PlanLightGroups(lights, options);
        var tooSmall = new HashSet<string>(plan.Ghosts.SelectMany(static ghost => ghost.Frames).Select(PlaceOf), StringComparer.OrdinalIgnoreCase);
        // A light in neither the stacked groups nor the too-small ones belongs to a group the filter dropped.
        var kept = new HashSet<string>(plan.SubGroups.SelectMany(static sub => sub.Frames).Select(PlaceOf), StringComparer.OrdinalIgnoreCase);
        var filteredOut = new HashSet<string>(lights.Select(PlaceOf).Where(place => !kept.Contains(place) && !tooSmall.Contains(place)), StringComparer.OrdinalIgnoreCase);
        return (tooSmall, filteredOut);
    }
}
