using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Grading;

namespace TianWen.Lib.Imaging.Stacking;

public sealed partial class StackingPipeline
{
    /// <summary>
    /// The end of a grading run's group (<see cref="StackingOptions.MeasureOnly"/>, #2649): the lights the measure pass just calibrated and
    /// measured are judged by the stack's own judges, the quality gate (<see cref="FrameQualityFilter.Filter"/>) and the cloud judge
    /// (<see cref="CloudRejection.Rejected"/>), with the person's hand rejects and keeps as the stack applies them, and nothing is registered.
    /// </summary>
    /// <remarks>
    /// The full stack draws its gate after registration, over the lights that registered; a grading draws it over every measured light,
    /// so a light that would not register still counts in the baseline here. The stack handed this grading's verdicts draws no gate of its
    /// own (<see cref="StackingOptions.Graded"/>), so the lights it stacks are the ones this kept.
    /// </remarks>
    private async Task<GroupResult> JudgeMeasuredAsync(string slug, List<FrameInfo> lightList,
        List<(FrameInfo Frame, FrameMetrics Metrics, float Score, StarList Stars)> measured,
        ImmutableDictionary<string, LightGrade>.Builder? grades, Stopwatch groupSw, StageTimings timings, CancellationToken ct)
    {
        var handRejected = new HashSet<string>(options.RejectedByHand.IsDefaultOrEmpty ? [] : options.RejectedByHand.Select(FrameReassignment.Normalise), StringComparer.OrdinalIgnoreCase);
        var keptByHand = new HashSet<string>(options.KeptByHand.IsDefaultOrEmpty ? [] : options.KeptByHand.Select(FrameReassignment.Normalise), StringComparer.OrdinalIgnoreCase);
        string PlaceOf(FrameInfo light) => FrameReassignment.PlaceOf(options.DataRoot, light.Path) ?? Path.GetFileName(light.Path);

        // A mosaic's lights are held against those of their own panel, as the stack does it (JudgeAsync); a light in no panel is left out there for that, so nothing is said of it here.
        var panelOf = options.Mosaic ? await PanelsOfAsync(measured, ct) : null;
        // The gate's baseline is every measured light the person did not leave out, as the stack's is every matched light they did not.
        var judged = measured.Where(m => !handRejected.Contains(PlaceOf(m.Frame)) && panelOf?.ContainsKey(m.Frame.Path) is not false).ToList();
        var gate = new Dictionary<string, FrameRejectReason>(StringComparer.OrdinalIgnoreCase);
        ManifestGateLimits? limits = null;
        if (options.QualityRejectSigma is { } sigma && sigma > 0f && judged.Count >= 4)
        {
            var result = FrameQualityFilter.Filter([.. judged.Select(static m => m.Metrics)], sigma, guiding: [.. judged.Select(static m => m.Frame.Meta.Guiding)],
                panels: panelOf is null ? default : JudgedBeside(judged.Select(m => (m.Frame, panelOf[m.Frame.Path]))));
            // The lines for a mosaic are no panel's own, as in the stack.
            limits = panelOf is not null ? null : new ManifestGateLimits
            {
                HfdAbove = result.Limits.HfdAbove,
                EllipticityAbove = result.Limits.EllipticityAbove,
                StarsBelow = result.Limits.StarsBelow,
                GuidingAbove = result.Limits.GuidingAbove,
                GuidingIsPeak = result.Limits.GuidingIsPeak,
                FloorTriggered = result.FloorTriggered,
            };
            for (var i = 0; i < judged.Count; i++)
            {
                gate[judged[i].Frame.Path] = result.Reasons[i];
            }
        }

        // Cloud and twilight over every graded light of the group, as the stack's judge reads them, where the cloud option is on.
        var cloud = ImmutableDictionary<string, LightGradeVerdict>.Empty;
        if (options.RejectCloud && grades is { Count: > 0 })
        {
            ImmutableArray<LightGradeReference> references = external is null || !options.ClearNightReferences
                ? []
                : await LightGradeReferenceStore.LoadAsync(external, ct);
            var toJudge = grades.ToImmutable();
            cloud = CloudRejection.Rejected(panelOf is null ? toJudge : GradedByPanel(toJudge, panelOf), references);
        }

        var byPath = measured.ToDictionary(static m => m.Frame.Path, StringComparer.OrdinalIgnoreCase);
        var answer = ImmutableArray.CreateBuilder<MeasuredLight>(lightList.Count);
        foreach (var light in lightList)
        {
            var place = PlaceOf(light);
            var metrics = byPath.TryGetValue(light.Path, out var m) ? m.Metrics : default;
            LightGrade? grade = grades is not null && grades.TryGetValue(light.Path, out var g) ? g : null;
            var each = new MeasuredLight(place, slug, metrics, grade,
                gate.TryGetValue(light.Path, out var reason) ? reason : FrameRejectReason.Kept,
                cloud.TryGetValue(light.Path, out var verdict) ? CloudRejection.InWords(verdict) : string.Empty,
                LeftOutByHand: handRejected.Contains(place),
                KeptByHand: keptByHand.Contains(place));
            answer.Add(each);
            var name = Path.GetFileNameWithoutExtension(light.Path);
            var said = each.LeftOutByHand ? "left out by hand"
                : each.LeftOut is { } why ? why.Words
                : each.KeptByHand && (each.Gate != FrameRejectReason.Kept || each.CloudWords.Length > 0) ? "kept by hand over the grade"
                : $"kept, HFD {metrics.MedianHfd:0.00} px, {metrics.StarCount} stars";
            logger.LogInformation("  [grade] {Name}: {Said}", name, said);
            progress?.Report(new StackingProgress(StackingPhase.Measuring, slug, lightList.Count, lightList.Count) { Item = $"{name}: {said}" });
        }

        var lights = answer.ToImmutable();
        logger.LogInformation("[grade] {Slug}: {Kept} of {Total} lights kept ({Quality} for quality, {Cloud} for cloud or twilight, {Hand} by hand) in {Seconds:F1}s",
            slug, lights.Count(static l => l.Kept), lights.Length,
            lights.Count(static l => l.LeftOut?.Cause == GradedOutCause.Quality), lights.Count(static l => l.LeftOut?.Cause == GradedOutCause.Cloud),
            lights.Count(static l => l.LeftOutByHand), groupSw.Elapsed.TotalSeconds);
        return new GroupResult(slug, lightList.Count, lights.Count(static l => l.Kept), Result: null, MasterFitsPath: null,
            PreviewPngPath: null, Elapsed: groupSw.Elapsed, Stages: timings.Snapshot())
        {
            Measured = lights,
            GateLimits = limits,
        };
    }
}
