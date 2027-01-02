using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Grading;

namespace TianWen.Lib.Imaging.Stacking;

public sealed partial class StackingPipeline
{
    /// <summary>A light that has a place on the reference.</summary>
    /// <param name="Light">The light.</param>
    /// <param name="Starless">Its plate without stars, where the run takes them out.</param>
    /// <param name="Transform">From its pixels to the reference's, the comet held still where the stack is on one.</param>
    /// <param name="StarTransform">The same with the stars held still.</param>
    /// <param name="Metrics">What its stars measure.</param>
    private readonly record struct MatchedLight(FrameInfo Light, FrameInfo? Starless, Matrix3x2 Transform, Matrix3x2 StarTransform, FrameMetrics Metrics)
    {
        /// <summary>Exactly where it lies on a mosaic's canvas; null in any other stack, whose <see cref="Transform"/> says all of it.</summary>
        public LightPatches? Place { get; init; }

        /// <summary>The number of its panel in a mosaic.</summary>
        public int Panel { get; init; }
    }

    /// <summary>What <see cref="JudgeAsync"/> came to.</summary>
    /// <param name="Kept">The lights to stack.</param>
    /// <param name="Limits">The lines that the quality gate drew, for the manifest; null where it drew none.</param>
    /// <param name="LeftOutForQuality">How many lights the gate left out.</param>
    /// <param name="LeftOutForCloud">How many the cloud judge did.</param>
    private readonly record struct Judged(List<MatchedLight> Kept, ManifestGateLimits? Limits, int LeftOutForQuality, int LeftOutForCloud);

    /// <summary>
    /// Leaves out of <paramref name="lights"/> what a person, a grading step, the quality gate or the cloud judge says of them.
    /// </summary>
    /// <remarks>
    /// A mosaic's lights show different parts of the sky, with other stars and another brightness. So the gate holds each against the others of its panel, by how far off those usually are
    /// (<see cref="FrameQualityFilter.Filter"/>), and the cloud judge takes each panel for an object of its own (<see cref="GradedByPanel"/>).
    /// </remarks>
    /// <param name="slug">The group's name.</param>
    /// <param name="lightList">All of the group's lights.</param>
    /// <param name="lights">Those that registered, each judged beside the others.</param>
    /// <param name="mosaic">Whether they are a mosaic's, each with the number of its panel.</param>
    /// <param name="manifest">The manifest that drives the run, whose frames were judged when it was written.</param>
    /// <param name="manifestFates">What becomes of each light, for the manifest this run writes: updated for those left out.</param>
    /// <param name="frameExtras">What is recorded of each light by its path: the gate's reasons are put in.</param>
    /// <param name="cloudGrades">The viewer's grade of each light by its path; null where clouds are not asked about.</param>
    /// <param name="ct">Ends it.</param>
    private async Task<Judged> JudgeAsync(string slug, List<FrameInfo> lightList, List<MatchedLight> lights, bool mosaic, StackManifest? manifest,
        List<(FrameInfo Frame, FrameFate Fate, Matrix3x2? Star)> manifestFates, Dictionary<string, (FrameMetrics Metrics, FrameRejectReason Reasons)> frameExtras,
        ImmutableDictionary<string, LightGrade>? cloudGrades, CancellationToken ct)
    {
        var matched = lights;
        ManifestGateLimits? recordedLimits = null;
        // Post-registration quality filter at StackingOptions.QualityRejectSigma
        // (FrameQualityFilter.DefaultSigma unless set; 0 runs no relative gate). Drops frames whose median
        // HFD or ellipticity exceeds the session's median + sigma * MAD
        // threshold, capped at the worst 20% by severity (the 80% keep
        // floor in FrameQualityFilter). One log line per dropped frame
        // so the audit is per-frame, not just a count.
        var leftOutForQuality = 0;

        // The person's own word (#1644): a light left out by hand goes before the gate draws its lines, so it sets no baseline, and
        // a light kept by hand is never left out by the gate or the cloud judge below.
        var handRejected = new HashSet<string>(options.RejectedByHand.IsDefaultOrEmpty ? [] : options.RejectedByHand.Select(FrameReassignment.Normalise), StringComparer.OrdinalIgnoreCase);
        var keptByHand = new HashSet<string>(options.KeptByHand.IsDefaultOrEmpty ? [] : options.KeptByHand.Select(FrameReassignment.Normalise), StringComparer.OrdinalIgnoreCase);
        string PlaceOfLight(FrameInfo light) => FrameReassignment.PlaceOf(options.DataRoot, light.Path) ?? Path.GetFileName(light.Path);
        if (handRejected.Count > 0)
        {
            var remaining = new List<MatchedLight>(matched.Count);
            foreach (var m in matched)
            {
                if (!handRejected.Contains(PlaceOfLight(m.Light)))
                {
                    remaining.Add(m);
                    continue;
                }

                var handName = Path.GetFileNameWithoutExtension(m.Light.Path);
                logger.LogInformation("  [hand] reject {Name}: left out by hand", handName);
                progress?.Report(new StackingProgress(StackingPhase.Registering, slug, matched.Count, lightList.Count)
                {
                    Item = $"{handName}: left out by hand",
                });
                for (var f = 0; f < manifestFates.Count; f++)
                {
                    if (ReferenceEquals(manifestFates[f].Frame, m.Light))
                    {
                        manifestFates[f] = (manifestFates[f].Frame, FrameFate.SkippedHandReject, manifestFates[f].Star);
                        break;
                    }
                }
            }

            matched = remaining;
        }

        // A grading went before (#2649): for a group whose every light it judged, what it left out goes here with the fate it gave, its gate's
        // reasons and lines are recorded as this stack's own (so Inspect after the stack says what the grade said), and the gate and the cloud
        // judge below stand down, so the lights stacked are the ones the grade kept on the same numbers. A light kept by hand is stacked all
        // the same. A group with a light the grading never saw, or judged among another group (the stack's settings group the lights otherwise:
        // a temperature tolerance, a pier side split), is judged here as if no grading went before, with the grading's own cut and cloud
        // choice, and says so: never stacked unjudged, nor on another group's baselines.
        var takeGrade = false;
        // A run driven by a manifest stacks the frames that the manifest names, for they were judged when it was written. Judged again, on lines drawn over the
        // survivors alone, they would be cut a second time, and of a starless layer every plate on which nothing at all was found went as a frame without stars:
        // two layers of one night that no longer had the same depth, which is what the manifest is there to prevent. So the gate and the cloud judge below stand
        // down for it, and it records the lines the manifest does. What a grading step or a person says of a light still counts.
        var whoJudges = manifest is null ? "the stack judges this group itself" : "its frames stay the manifest's";
        if (options.Graded is { } graded)
        {
            var unseen = 0;
            var otherGroup = 0;
            foreach (var m in matched)
            {
                if (!graded.Lights.TryGetValue(FrameReassignment.Normalise(PlaceOfLight(m.Light)), out var seen))
                {
                    unseen++;
                }
                else if (!string.Equals(seen.Group, slug, StringComparison.Ordinal))
                {
                    otherGroup++;
                }
            }

            if (unseen > 0)
            {
                logger.LogWarning("  [grade] {Unseen} of {Total} matched lights were not graded (the stack's settings take lights the Grade step's do not): {Who}",
                    unseen, matched.Count, whoJudges);
            }
            else if (otherGroup > 0)
            {
                logger.LogWarning("  [grade] {Other} of {Total} matched lights were graded in another group (the stack's settings group the lights otherwise): {Who}",
                    otherGroup, matched.Count, whoJudges);
            }
            else
            {
                takeGrade = true;
            }
        }

        if (takeGrade && options.Graded is { } byGrade)
        {
            recordedLimits = byGrade.Limits.TryGetValue(slug, out var gradeLimits) ? gradeLimits : null;
            var remaining = new List<MatchedLight>(matched.Count);
            foreach (var m in matched)
            {
                var place = FrameReassignment.Normalise(PlaceOfLight(m.Light));
                var light = byGrade.Lights[place];
                frameExtras[m.Light.Path] = (m.Metrics, light.Gate);
                if (light.LeftOut is not { } why || keptByHand.Contains(place))
                {
                    remaining.Add(m);
                    continue;
                }

                var gradedName = Path.GetFileNameWithoutExtension(m.Light.Path);
                logger.LogInformation("  [grade] {Name}: {Why}", gradedName, why.Words);
                progress?.Report(new StackingProgress(StackingPhase.Registering, slug, matched.Count, lightList.Count)
                {
                    Item = $"{gradedName}: {why.Words}",
                });
                var fate = why.Cause == GradedOutCause.Cloud ? FrameFate.SkippedCloud : FrameFate.SkippedQualityReject;
                for (var f = 0; f < manifestFates.Count; f++)
                {
                    if (ReferenceEquals(manifestFates[f].Frame, m.Light))
                    {
                        manifestFates[f] = (manifestFates[f].Frame, fate, manifestFates[f].Star);
                        break;
                    }
                }
            }

            logger.LogInformation("  [grade] {Left} of {Total} matched lights left out by the grading that went before", matched.Count - remaining.Count, matched.Count);
            matched = remaining;
        }

        if (!takeGrade && manifest is not null)
        {
            recordedLimits = manifest.GateLimits;
            logger.LogInformation("  [quality] the {Matched} frames are the manifest's, judged when it was written: neither the gate nor the cloud judge looks at them again", matched.Count);
        }
        else if (!takeGrade && (options.Graded is { } gradedBefore ? gradedBefore.QualityRejectSigma : options.QualityRejectSigma) is { } qSigma && qSigma > 0f && matched.Count >= 4)
        {
            var metricsArr = new FrameMetrics[matched.Count];
            for (var i = 0; i < matched.Count; i++) metricsArr[i] = matched[i].Metrics;
            var guidingArr = new GuidingStats?[matched.Count];
            for (var i = 0; i < matched.Count; i++) guidingArr[i] = matched[i].Light.Meta.Guiding;
            int[] beside = mosaic ? JudgedBeside(matched.Select(static light => (light.Light, light.Panel))) : [];
            var filterResult = FrameQualityFilter.Filter(metricsArr, qSigma, guiding: guidingArr, panels: beside);
            if (filterResult.LimitsOfPanels is { } limitsOfPanels)
            {
                logger.LogInformation("  [quality] each light is held against the others of its panel that were exposed alike, and how far off is usual is read off those, and off all panels where they are few");
                foreach (var (number, lines) in limitsOfPanels.OrderBy(static panel => panel.Key))
                {
                    MatchedLight[] judgedTogether = [.. matched.Where((_, i) => beside[i] == number)];
                    logger.LogInformation("  [quality] panel {Panel}, {Count} lights of {Whose}: drops {Lines}", judgedTogether[0].Panel + 1, judgedTogether.Length,
                        StackCalibration.NameOf([.. judgedTogether.Select(static light => light.Light)]), lines.InWords());
                }
            }
            var drops = filterResult.LimitsOfPanels is null ? filterResult.Limits.InWords() : "what is past the lines of its panel";
            // The lines for a mosaic are those of a panel that is like the middle of all. No panel of it need be, so they are not recorded.
            recordedLimits = mosaic ? null : new ManifestGateLimits
            {
                HfdAbove = filterResult.Limits.HfdAbove,
                EllipticityAbove = filterResult.Limits.EllipticityAbove,
                StarsBelow = filterResult.Limits.StarsBelow,
                GuidingAbove = filterResult.Limits.GuidingAbove,
                GuidingIsPeak = filterResult.Limits.GuidingIsPeak,
                FloorTriggered = filterResult.FloorTriggered,
            };
            var gateKept = 0;
            for (var i = 0; i < matched.Count; i++)
            {
                var drawn = filterResult.Reasons[i];
                frameExtras[matched[i].Light.Path] = (matched[i].Metrics, drawn);
                if (drawn != FrameRejectReason.Kept && matched[i].Metrics.StarCount > 0 && keptByHand.Contains(PlaceOfLight(matched[i].Light)))
                {
                    logger.LogInformation("  [quality] keep {Name} by hand: the gate would have left it out ({Reason})", Path.GetFileNameWithoutExtension(matched[i].Light.Path), drawn);
                    filterResult.Reasons[i] = FrameRejectReason.Kept;
                }

                if (filterResult.Reasons[i] == FrameRejectReason.Kept)
                {
                    gateKept++;
                }
            }

            if (gateKept < matched.Count)
            {
                if (filterResult.FloorTriggered)
                {
                    logger.LogInformation(
                        "  [quality] sigma={Sigma:F2} -- FLOOR triggered: MAD threshold would over-cut, capped to worst {N}/{Total} by severity; drops {Lines}",
                        qSigma, matched.Count - gateKept, matched.Count, drops);
                }
                else
                {
                    logger.LogInformation(
                        "  [quality] sigma={Sigma:F2}: rejecting {N}/{Total} frames; drops {Lines}",
                        qSigma, matched.Count - gateKept, matched.Count, drops);
                }
                // No calibrated-frame cache rides alongside matched any more, which retires a whole
                // failure class by construction: the index-keyed cache used to need rebuilding here
                // in lockstep with the filtered list, and skipping that paired new matched[K+] with
                // OLD cache[K+]'s pixels -- the wrong calibrated frame under the right transform,
                // visible as chromatic speckle on SoL pier-side drizzle masters. The producers load
                // frames themselves when integration streams, indexed off the final matched list.
                var filtered = new List<MatchedLight>(gateKept);
                for (var i = 0; i < matched.Count; i++)
                {
                    var reason = filterResult.Reasons[i];
                    if (reason == FrameRejectReason.Kept)
                    {
                        filtered.Add(matched[i]);
                    }
                    else
                    {
                        var m = matched[i].Metrics;
                        var rejName = Path.GetFileNameWithoutExtension(matched[i].Light.Path);
                        logger.LogInformation(
                            "  [quality] reject {Name} reason={Reason} hfd={Hfd:F2} ecc={Ecc:F3} stars={Stars} guide={Guide}",
                            rejName, reason, m.MedianHfd, m.MedianEllipticity, m.StarCount,
                            GuidingText(matched[i].Light.Meta.Guiding, filterResult.Limits.GuidingIsPeak));
                        progress?.Report(new StackingProgress(StackingPhase.Registering, slug, matched.Count, lightList.Count)
                        {
                            Item = $"{rejName}: left out for quality ({reason}), HFD {m.MedianHfd:0.00} px, ellipticity {m.MedianEllipticity:0.000}, {m.StarCount} stars",
                        });
                        // The manifest must say REJECTED rather than matched, or the other layer
                        // silently includes a frame this one threw away and the two differ in depth.
                        for (var f = 0; f < manifestFates.Count; f++)
                        {
                            if (ReferenceEquals(manifestFates[f].Frame, matched[i].Light))
                            {
                                manifestFates[f] = (manifestFates[f].Frame, FrameFate.SkippedQualityReject, manifestFates[f].Star);
                                break;
                            }
                        }
                    }
                }
                leftOutForQuality = matched.Count - filtered.Count;
                matched = filtered;
            }
            else
            {
                logger.LogInformation("  [quality] sigma={Sigma:F2}: no frames rejected", qSigma);
            }
        }

        // Cloud and twilight, by the viewer's verdict over every graded light of the group (the baselines read the whole group,
        // as the viewer's do over a folder), then applied to the frames still matched.
        var leftOutForCloud = 0;
        if (!takeGrade && manifest is null && cloudGrades is { Count: > 0 })
        {
            // The rig's clear nights the viewer keeps (#1976), so a run cloudy from first light to last is judged against them and not
            // against itself, as the viewer judges it. No IExternal (a host with no data folder) judges on the group's own baselines,
            // and so does a run told to leave this computer's memory out (ClearNightReferences off: a workbench step, #2467).
            ImmutableArray<LightGradeReference> references = external is null || !options.ClearNightReferences
                ? []
                : await LightGradeReferenceStore.LoadAsync(external, ct);
            var rejected = CloudRejection.Rejected(!mosaic ? cloudGrades
                : GradedByPanel(cloudGrades, matched.ToDictionary(static light => light.Light.Path, static light => light.Panel, StringComparer.OrdinalIgnoreCase)), references);
            var kept = new List<MatchedLight>(matched.Count);
            foreach (var m in matched)
            {
                if (!rejected.TryGetValue(m.Light.Path, out var verdict))
                {
                    kept.Add(m);
                    continue;
                }

                if (keptByHand.Contains(PlaceOfLight(m.Light)))
                {
                    logger.LogInformation("  [cloud] keep {Name} by hand: the cloud judge would have left it out ({Why})", Path.GetFileNameWithoutExtension(m.Light.Path), CloudRejection.InWords(verdict));
                    kept.Add(m);
                    continue;
                }
                logger.LogInformation("  [cloud] reject {Name}: {Why}", Path.GetFileNameWithoutExtension(m.Light.Path), CloudRejection.InWords(verdict));
                progress?.Report(new StackingProgress(StackingPhase.Registering, slug, matched.Count, lightList.Count)
                {
                    Item = $"{Path.GetFileNameWithoutExtension(m.Light.Path)}: left out for cloud or twilight, {CloudRejection.InWords(verdict)}",
                });
                for (var f = 0; f < manifestFates.Count; f++)
                {
                    if (ReferenceEquals(manifestFates[f].Frame, m.Light))
                    {
                        manifestFates[f] = (manifestFates[f].Frame, FrameFate.SkippedCloud, manifestFates[f].Star);
                        break;
                    }
                }
            }
            logger.LogInformation("  [cloud] {Rejected} of {Total} matched frames left out for cloud or twilight", matched.Count - kept.Count, matched.Count);
            leftOutForCloud = matched.Count - kept.Count;
            matched = kept;
        }

        return new Judged(matched, recordedLimits, leftOutForQuality, leftOutForCloud);
    }
}
