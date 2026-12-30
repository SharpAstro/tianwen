using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The headless half of Inspect (#1644), in memory: a row for each light with its metrics, its own guiding (or unknown), its grade, the lines
/// the stack's own gate draws and what becomes of it, before a stack from the grading and after one from what the stack recorded. No pixel is read.
/// </summary>
public sealed class LightInspectionTests
{
    private const string Folder = "C:/capture";

    private static DetectedFile File(string place, GuidingStats? guiding = null)
        => new(place, $"{Folder}/{place}", FrameType.Light, FrameType.Light, "IMAGETYP = Light", Unsure: false, Reassigned: false, 60, "L", -10f, 100, "Synth", Guiding: guiding);

    private static DetectedGroup GroupOf(params DetectedFile[] files)
        => new(DetectedGroupKind.Lights, "Lights", "M31 · 60 s", [.. files], Slug: "m31_light_60s");

    private static LightGrade Graded(float hfd, int stars = 100, float ellipticity = 0.1f, float sky = 300f)
        => new(default, new FrameMetrics(hfd, hfd * 1.1f, ellipticity, stars), Score: 1f, SkyLevel: sky);

    // Eight lights with a slightly varying HFD, and one far off: the gate has a spread to measure it against.
    private static (DetectedGroup Group, Dictionary<string, LightGrade> Grades) Night(float outlierHfd = 6f, int count = 9)
    {
        var files = Enumerable.Range(0, count).Select(i => File($"Lights/l_{i:D2}.fits")).ToArray();
        var grades = new Dictionary<string, LightGrade>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < count; i++)
        {
            grades[files[i].Place] = Graded(i == count - 1 ? outlierHfd : 2.0f + (i % 3) * 0.05f);
        }

        return (GroupOf(files), grades);
    }

    [Fact]
    public void ARowForEachLightWithItsMetricsAndTheLinesTheStacksOwnGateDraws()
    {
        var (group, grades) = Night();
        var settings = new StackSettings();

        var inspection = LightInspection.Before(group, grades, settings);

        inspection.Basis.ShouldBe(InspectionBasis.BeforeStacking);
        inspection.Rows.Length.ShouldBe(9);
        var first = inspection.Rows[0];
        (first.Measured, first.Hfd, first.Stars, first.Background).ShouldBe((true, 2.0f, 100, 300f));
        // The lines are FrameQualityFilter.Filter's own, over the same metrics at the step's sigma.
        var drawn = FrameQualityFilter.Filter([.. group.Files.OrderBy(static f => f.Place, StringComparer.OrdinalIgnoreCase).Select(f => grades[f.Place].Metrics)], settings.QualityRejectSigma);
        inspection.Limits.ShouldBe(drawn.Limits);
        inspection.Limits.Drawn.ShouldBeTrue();
        var outlier = inspection.Rows[^1];
        outlier.GateReasons.HasFlag(FrameRejectReason.HfdTooBroad).ShouldBeTrue();
        outlier.Outcome.ShouldBe(InspectedOutcome.LeftOutByGate);
        inspection.Rows.Take(8).ShouldAllBe(static row => row.Outcome == InspectedOutcome.Stacked);
    }

    [Fact]
    public void ALightNotYetGradedReadsUnmeasuredNeverGood()
    {
        var (group, grades) = Night();
        grades.Remove("Lights/l_03.fits");

        var inspection = LightInspection.Before(group, grades, new StackSettings());

        var row = inspection.Rows.Single(static each => each.Place == "Lights/l_03.fits");
        (row.Measured, row.Outcome).ShouldBe((false, InspectedOutcome.Unmeasured));
        float.IsNaN(row.Hfd).ShouldBeTrue("a metric not read is NaN, never zero");
        inspection.Rows.Where(static each => each.Measured).Count().ShouldBe(8);
        // With nothing graded there is nothing to draw a line over, and every light reads unmeasured.
        var none = LightInspection.Before(group, new Dictionary<string, LightGrade>(), new StackSettings());
        none.Limits.Drawn.ShouldBeFalse();
        none.Rows.ShouldAllBe(static each => each.Outcome == InspectedOutcome.Unmeasured);
        string.Join('\n', none.Describe()).ShouldContain("not measured");
    }

    // The stack stacks no group under StackCalibration.MinSubGroupFrames lights: a light of such a group reads left out for it, graded or not,
    // sets no line, and no keep reaches it; a hand reject is still the person's word.
    [Fact]
    public void ALightOfAGroupTooSmallToStackIsLeftOutForItAndNoKeepReachesIt()
    {
        var files = Enumerable.Range(0, 3).Select(i => File($"Lights/s_{i:D2}.fits")).ToArray();
        var grades = new Dictionary<string, LightGrade>(StringComparer.OrdinalIgnoreCase) { [files[0].Place] = Graded(2.0f), [files[1].Place] = Graded(2.1f) };
        var tooSmall = files.Select(static f => f.Place).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var inspection = LightInspection.Before(GroupOf(files), grades, new StackSettings { Keep = ["Lights/s_01.fits"], Reject = ["Lights/s_02.fits"] }, tooSmall);

        inspection.Limits.Drawn.ShouldBeFalse("the stack's gate never sees a group it does not stack");
        var (graded, kept, rejected) = (inspection.Rows[0], inspection.Rows[1], inspection.Rows[2]);
        (graded.Measured, graded.Outcome, graded.IsLeftOut, graded.CanRestore).ShouldBe((true, InspectedOutcome.GroupTooSmall, true, false));
        graded.OutcomeWords.ShouldBe($"left out: a group needs {StackCalibration.MinSubGroupFrames} or more lights");
        (kept.IsLeftOut, kept.OutcomeWords).ShouldBe((true, $"kept by you, but left out: a group needs {StackCalibration.MinSubGroupFrames} or more lights"));
        (rejected.Outcome, rejected.OutcomeWords).ShouldBe((InspectedOutcome.LeftOutByHand, "left out by you"));
        // A light the grading has not reached is left out with its group all the same.
        LightInspection.Before(GroupOf(files), new Dictionary<string, LightGrade>(), new StackSettings(), tooSmall).Rows
            .ShouldAllBe(static row => row.Outcome == InspectedOutcome.GroupTooSmall);
        string.Join('\n', inspection.Describe()).ShouldContain("a group needs");
    }

    // R3.5: a group the stack's group filter drops is never stacked either, so it reads left out for the filter, never "stacked".
    [Fact]
    public void ALightOfAGroupTheGroupFilterLeavesOutIsLeftOutForItAndNoKeepReachesIt()
    {
        var files = Enumerable.Range(0, 5).Select(i => File($"Lights/s_{i:D2}.fits")).ToArray();
        var grades = files.ToDictionary(static f => f.Place, static _ => Graded(2.0f), StringComparer.OrdinalIgnoreCase);
        var filteredOut = files.Select(static f => f.Place).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var inspection = LightInspection.Before(GroupOf(files), grades, new StackSettings { Keep = ["Lights/s_01.fits"] }, filteredOut: filteredOut);

        inspection.Limits.Drawn.ShouldBeFalse("the stack's gate never sees a group it does not stack");
        var graded = inspection.Rows[0];
        (graded.Outcome, graded.IsLeftOut, graded.CanRestore, graded.OutcomeWords).ShouldBe((InspectedOutcome.GroupFilteredOut, true, false, "left out: " + InspectedLight.GroupFilteredOutWords));
        inspection.Rows[1].OutcomeWords.ShouldBe("kept by you, but left out: " + InspectedLight.GroupFilteredOutWords);
        LightInspection.Before(GroupOf(files), new Dictionary<string, LightGrade>(), new StackSettings(), filteredOut: filteredOut).Rows
            .ShouldAllBe(static row => row.Outcome == InspectedOutcome.GroupFilteredOut);
    }

    [Fact]
    public void GuidingIsThatOfTheLightsOwnExposureAndUnknownWhereItsCardsStateNone()
    {
        // Nine lights with a guide peak of 0.5 to 0.7 arcsec, one with a gust, and one that states none.
        var files = Enumerable.Range(0, 10)
            .Select(i => File($"Lights/g_{i:D2}.fits", i == 9 ? null : new GuidingStats(0.3f, 0.2f, 0.2f, i == 8 ? 4f : 0.5f + (i % 3) * 0.1f, 50)))
            .ToArray();
        var grades = files.ToDictionary(static f => f.Place, static _ => Graded(2.0f), StringComparer.OrdinalIgnoreCase);

        var inspection = LightInspection.Before(GroupOf(files), grades, new StackSettings());

        inspection.Limits.GuidingDrawn.ShouldBeTrue();
        inspection.Limits.GuidingIsPeak.ShouldBeTrue();
        var gust = inspection.Rows.Single(static row => row.Place == "Lights/g_08.fits");
        gust.GateReasons.HasFlag(FrameRejectReason.GuidingTooPoor).ShouldBeTrue();
        gust.Guiding.ShouldNotBeNull().Peak.ShouldBe(4f);
        var unknown = inspection.Rows.Single(static row => row.Place == "Lights/g_09.fits");
        unknown.Guiding.ShouldBeNull();
        (unknown.Measured, unknown.GateReasons, unknown.Outcome).ShouldBe((true, FrameRejectReason.Kept, InspectedOutcome.Stacked), "unknown guiding is never judged poor");
        string.Join('\n', inspection.Describe()).ShouldContain("unknown");
    }

    [Fact]
    public void AHandRejectIsLeftOutAndSetsNoLineAndAKeepPutsAGateRejectBack()
    {
        var (group, grades) = Night();
        var plain = LightInspection.Before(group, grades, new StackSettings());

        // Rejecting a typical light by hand moves the lines (it no longer sets the baseline) and reads as left out by hand.
        var rejected = LightInspection.Before(group, grades, new StackSettings { Reject = ["Lights/l_00.fits"] });
        rejected.Rows[0].Outcome.ShouldBe(InspectedOutcome.LeftOutByHand);
        rejected.Rows[0].Hand.ShouldBe(HandState.Rejected);
        plain.Limits.Drawn.ShouldBeTrue();
        var others = group.Files.Where(static f => f.Place != "Lights/l_00.fits").OrderBy(static f => f.Place, StringComparer.OrdinalIgnoreCase).Select(f => grades[f.Place].Metrics).ToArray();
        rejected.Limits.ShouldBe(FrameQualityFilter.Filter(others, new StackSettings().QualityRejectSigma).Limits, "a light left out by hand sets no baseline, as in the stack");

        // Keeping the outlier the gate drops reads as kept by hand, with the reason the gate would have given.
        var kept = LightInspection.Before(group, grades, new StackSettings { Keep = ["Lights/l_08.fits"] });
        var row = kept.Rows[^1];
        (row.Outcome, row.Hand).ShouldBe((InspectedOutcome.KeptByHand, HandState.Kept));
        row.GateReasons.HasFlag(FrameRejectReason.HfdTooBroad).ShouldBeTrue();
    }

    [Fact]
    public void AfterAStackTheRowsAreWhatTheStackRecordedAndNothingIsMeasuredAgain()
    {
        var group = GroupOf(File("Lights/a.fits"), File("Lights/b.fits"), File("Lights/c.fits"), File("Lights/d.fits"), File("Lights/e.fits"));
        ManifestFrame Frame(string name, FrameFate fate, float hfd, string? reasons = null, float peak = float.NaN)
            => new($"{Folder}/Lights/{name}.fits", name, fate, DateTimeOffset.UnixEpoch, null,
                Metrics: new ManifestMetrics { Hfd = hfd, Fwhm = hfd * 1.1f, Ellipticity = 0.12f, Stars = 80 },
                Guiding: float.IsFinite(peak) ? new ManifestGuiding { RmsTotal = 0.4f, Peak = peak, Samples = 40 } : null,
                RejectReasons: reasons, Background: 310f);
        var manifest = new StackManifest(StackManifest.CurrentSchemaVersion, "m31_light_60s", "test", DateTimeOffset.UnixEpoch, $"{Folder}/Lights/a.fits", "a", 5f, 100,
            [
                Frame("a", FrameFate.Matched, 2.0f, peak: 0.5f),
                Frame("b", FrameFate.SkippedQualityReject, 6.0f, nameof(FrameRejectReason.HfdTooBroad)),
                Frame("c", FrameFate.SkippedHandReject, 2.1f),
                Frame("d", FrameFate.Matched, 6.2f, nameof(FrameRejectReason.HfdTooBroad)),
                new ManifestFrame($"{Folder}/Lights/e.fits", "e", FrameFate.SkippedTooFewStars, DateTimeOffset.UnixEpoch, null),
            ],
            new ManifestGateLimits { HfdAbove = 2.5f, EllipticityAbove = 0.2f, StarsBelow = 40f, GuidingAbove = 1.5f, GuidingIsPeak = true });

        var inspection = LightInspection.After(group, Folder, manifest, new StackSettings { Keep = ["Lights/d.fits"] });

        inspection.Basis.ShouldBe(InspectionBasis.AfterStacking);
        inspection.Limits.ShouldBe(new FrameGateLimits(2.5f, 0.2f, 40f, 1.5f, true));
        inspection.Rows.Select(static row => row.Outcome).ShouldBe(
        [
            InspectedOutcome.Stacked, InspectedOutcome.LeftOutByGate, InspectedOutcome.LeftOutByHand, InspectedOutcome.KeptByHand, InspectedOutcome.LeftOutOtherwise,
        ]);
        var a = inspection.Rows[0];
        (a.Hfd, a.Stars, a.Background, a.Guiding!.Value.Peak).ShouldBe((2.0f, 80, 310f, 0.5f));
        inspection.Rows[1].GateReasons.ShouldBe(FrameRejectReason.HfdTooBroad);
        inspection.Rows[3].Hand.ShouldBe(HandState.Kept);
        // The last frame was never measured by the stack (too few stars): unmeasured, not good, and its fate says why.
        var e = inspection.Rows[4];
        (e.Measured, e.Fate).ShouldBe((false, FrameFate.SkippedTooFewStars));
        string.Join('\n', inspection.Describe()).ShouldContain("left out: too few stars");
    }

    private static ManifestFrame Recorded(string name, FrameFate fate, int stars = 80)
        => new($"{Folder}/Lights/{name}.fits", name, fate, DateTimeOffset.UnixEpoch, null,
            Metrics: stars > 0 ? new ManifestMetrics { Hfd = 2f, Fwhm = 2.2f, Ellipticity = 0.1f, Stars = stars } : null);

    private static LightInspection AfterOf(StackSettings settings, params ManifestFrame[] frames)
        => LightInspection.After(GroupOf([.. frames.Select(static f => File("Lights/" + System.IO.Path.GetFileName(f.Path)))]), Folder,
            new StackManifest(StackManifest.CurrentSchemaVersion, "m31_light_60s", "test", DateTimeOffset.UnixEpoch, frames[0].Path, "a", 5f, 100, [.. frames], null), settings);

    [Fact]
    public void RestoreIsOfferedOnlyForAGateACloudOrAHandRejectWhichAKeepOverrules()
    {
        var after = AfterOf(new StackSettings(),
            Recorded("gate", FrameFate.SkippedQualityReject), Recorded("cloud", FrameFate.SkippedCloud), Recorded("hand", FrameFate.SkippedHandReject),
            Recorded("stars", FrameFate.SkippedTooFewStars, stars: 0), Recorded("fit", FrameFate.SkippedNoQuadFit), Recorded("in", FrameFate.Matched));

        var can = after.Rows.Where(static row => row.CanRestore).Select(static row => System.IO.Path.GetFileNameWithoutExtension(row.Place)).Order(StringComparer.Ordinal).ToArray();

        can.ShouldBe(["cloud", "gate"],
            "a keep overrules only the gate and the cloud judge; the hand reject recorded is the person's to take back, which their reject list says");
        AfterOf(new StackSettings { Reject = ["Lights/hand.fits"] }, Recorded("hand", FrameFate.SkippedHandReject)).Rows[0].CanRestore.ShouldBeTrue();

        // Before a stack, a light the grading found no stars on is left out by registration, where no keep reaches.
        var (group, grades) = Night();
        grades["Lights/l_08.fits"] = Graded(6f, stars: 0);
        var before = LightInspection.Before(group, grades, new StackSettings());
        before.Rows[^1].Outcome.ShouldBe(InspectedOutcome.LeftOutOtherwise);
        before.Rows[^1].CanRestore.ShouldBeFalse();
        before.Rows[^2].CanReject.ShouldBeTrue();
    }

    [Fact]
    public void ALeftOutLightSaysWhyInAFewWordsAndAnyOtherSaysNothing()
    {
        var after = AfterOf(new StackSettings { Reject = ["Lights/hand.fits"], Keep = ["Lights/kept.fits", "Lights/back.fits"] },
            Recorded("hand", FrameFate.SkippedHandReject), Recorded("gate", FrameFate.SkippedQualityReject), Recorded("cloud", FrameFate.SkippedCloud),
            Recorded("stars", FrameFate.SkippedTooFewStars, stars: 0), Recorded("fit", FrameFate.SkippedNoQuadFit), Recorded("far", FrameFate.SkippedTooLittleInCommon),
            Recorded("twice", FrameFate.SkippedStarsTwice), Recorded("kept", FrameFate.SkippedTooFewStars, stars: 0), Recorded("back", FrameFate.SkippedQualityReject), Recorded("in", FrameFate.Matched));

        after.Rows.ToDictionary(static row => System.IO.Path.GetFileNameWithoutExtension(row.Place), static row => row.LeftOutWhy).ShouldBe(new Dictionary<string, string?>
        {
            ["hand"] = "by you",
            ["gate"] = "by the quality cut",
            ["cloud"] = "cloud or twilight",
            ["stars"] = "too few stars",
            ["fit"] = "no fit to the reference",
            ["far"] = "too little sky in common with the reference",
            ["twice"] = "every star twice, the telescope moved",
            ["kept"] = "too few stars, though you kept it",
            ["back"] = null,
            ["in"] = null,
        }, ignoreOrder: true);
    }

    [Fact]
    public void AfterAStackALightKeptByHandThatTheStackStillLeftOutSaysSoFromItsFate()
    {
        var keep = new StackSettings { Keep = ["Lights/stars.fits", "Lights/gate.fits", "Lights/cloud.fits"] };

        var after = AfterOf(keep, Recorded("stars", FrameFate.SkippedTooFewStars, stars: 0), Recorded("gate", FrameFate.SkippedQualityReject),
            Recorded("cloud", FrameFate.SkippedCloud), Recorded("fit", FrameFate.SkippedNoQuadFit));

        var words = after.Rows.ToDictionary(static row => System.IO.Path.GetFileNameWithoutExtension(row.Place), static row => row.OutcomeWords);
        words["stars"].ShouldBe("kept by you, but left out: too few stars");
        // A gate or cloud reject the keep overrules reads as put back: the next stack takes it.
        words["gate"].ShouldBe("put back by you");
        words["cloud"].ShouldBe("put back by you");
        words["fit"].ShouldBe("left out: no fit to the reference");
        // The warning colour follows the words: left out where no keep reaches, not where the keep puts the light back.
        after.Rows.Where(static row => row.IsLeftOut).Select(static row => System.IO.Path.GetFileNameWithoutExtension(row.Place)).Order(StringComparer.Ordinal).ShouldBe(["fit", "stars"]);
        string.Join('\n', after.Describe()).ShouldContain("kept by you, but left out: too few stars");

        // Before a stack the same: a keep of a light with no stars is said not to reach it.
        var (group, grades) = Night();
        grades["Lights/l_08.fits"] = Graded(6f, stars: 0);
        LightInspection.Before(group, grades, new StackSettings { Keep = ["Lights/l_08.fits"] }).Rows[^1].OutcomeWords.ShouldBe("kept by you, but left out: no stars found");
    }
}
