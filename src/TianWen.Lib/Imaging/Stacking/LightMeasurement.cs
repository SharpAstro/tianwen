using System.Collections.Immutable;
using TianWen.Lib.Imaging.Grading;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>Why a grading left a light out (#2649).</summary>
public enum GradedOutCause
{
    /// <summary>The quality gate: its stars broader, rounder or fewer than the group's line, or its guiding worse.</summary>
    Quality,

    /// <summary>The cloud judge: cloud or twilight over the light.</summary>
    Cloud,
}

/// <summary>A light a grading left out, and why in words a log line or a panel can carry (#2649).</summary>
/// <param name="Cause">The judge that left it out.</param>
/// <param name="Words">Why, as the stack's own log line says it.</param>
public sealed record GradedOut(GradedOutCause Cause, string Words);

/// <summary>One light as a grading judged it (#2649): the group it was judged in, what the quality gate's lines say of it, and why it was
/// left out, if it was.</summary>
/// <param name="Group">The name of the group the grading judged it among: its verdict is against that group's lights.</param>
/// <param name="Gate">The gate's reasons; <see cref="FrameRejectReason.Kept"/> where it passed or no gate ran.</param>
/// <param name="LeftOut">Why the grading left it out; null where it kept it.</param>
public sealed record GradedLight(string Group, FrameRejectReason Gate, GradedOut? LeftOut);

/// <summary>
/// What a grading hands the stack after it (#2649): every light it judged, by its place inside the frames folder, and the lines its gate drew
/// over each group, by the group's name. The stack records both in its manifest, so what it says of a light after it ran is what the
/// grade said, and takes the grade only for a group whose every light is here and was judged in a group of the same name. A group it
/// cannot take is judged by the stack with the grading's own cut and cloud choice, never the stack's: the Grade step is where they are set.
/// </summary>
/// <param name="Lights">Every light the grading judged, by normalised place.</param>
/// <param name="Limits">The gate's lines, by group name; a group with none (too few lights, or the gate off) is absent.</param>
/// <param name="QualityRejectSigma">The grading's quality cut, in spreads; 0 cut none.</param>
/// <param name="RejectCloud">Whether the grading left out the lights taken through cloud or in twilight.</param>
public sealed record GradeVerdicts(ImmutableDictionary<string, GradedLight> Lights, ImmutableDictionary<string, ManifestGateLimits> Limits,
    float QualityRejectSigma, bool RejectCloud);

/// <summary>
/// What one light measured in a grading run and what the judges made of it (#2649): the numbers the stack's own measure pass takes, on the
/// calibrated light, so the Grade step's numbers and the stack's are one set.
/// </summary>
/// <param name="Place">The light's place inside the frames folder, forward slashes (<see cref="FrameReassignment.PlaceOf"/>).</param>
/// <param name="Group">The group's name, as the stack names its master.</param>
/// <param name="Metrics">Its stars: median HFD, FWHM, ellipticity and count.</param>
/// <param name="Grade">Its whole grade (sky level, patchiness, twilight, the expected sky's inputs); null where the light gave none.</param>
/// <param name="Gate">What the quality gate drew for it; <see cref="FrameRejectReason.Kept"/> where it passed or no gate ran.</param>
/// <param name="CloudWords">Why the cloud judge left it out, or empty where it did not.</param>
/// <param name="LeftOutByHand">The person left it out.</param>
/// <param name="KeptByHand">The person kept it, over the gate and the cloud judge.</param>
public sealed record MeasuredLight(string Place, string Group, FrameMetrics Metrics, LightGrade? Grade, FrameRejectReason Gate, string CloudWords,
    bool LeftOutByHand = false, bool KeptByHand = false)
{
    /// <summary>Whether the light goes into the stack: not left out by hand, and kept by hand or passed by both judges.</summary>
    public bool Kept => !LeftOutByHand && (KeptByHand || (Gate == FrameRejectReason.Kept && CloudWords.Length == 0));

    /// <summary>Why a grading left it out, or null where it did not (a hand reject is the person's, not the grade's).</summary>
    public GradedOut? LeftOut => LeftOutByHand || KeptByHand ? null
        : Gate != FrameRejectReason.Kept ? new GradedOut(GradedOutCause.Quality, $"left out for quality ({Gate})")
        : CloudWords.Length > 0 ? new GradedOut(GradedOutCause.Cloud, $"left out for cloud or twilight, {CloudWords}")
        : null;
}
