using System;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The stacker's guiding line (#450): each light is judged on the guiding of its own exposure beside
/// HFD, ellipticity and star count. In-memory metrics, no files.
/// </summary>
public class GuidingGateTests
{
    private const float Sigma = 3f;

    private static FrameMetrics[] Metrics(int n)
    {
        var arr = new FrameMetrics[n];
        for (var i = 0; i < n; i++) arr[i] = new FrameMetrics(2.5f, 2.5f, 0.3f, StarCount: 1000);
        return arr;
    }

    /// <summary>A guided light: a small spread in the values so the MAD is not zero.</summary>
    private static GuidingStats Guided(int i, int samples = 40)
    {
        var rms = 0.5f + (i % 5) * 0.03f;
        return new GuidingStats(rms, rms, rms, Peak: rms * 2f, SampleCount: samples);
    }

    private static GuidingStats?[] GuidedSession(int n)
    {
        var g = new GuidingStats?[n];
        for (var i = 0; i < n; i++) g[i] = Guided(i);
        return g;
    }

    /// <summary>In a mosaic a panel whose night was windy is not thrown out for it, and in it, as in any other, the light that was guided worse than the rest of its panel is.</summary>
    [Fact]
    public void AWindyNightDoesNotCostAMosaicItsPanel()
    {
        var metrics = Metrics(30);
        var panels = new int[30];
        var guiding = new GuidingStats?[30];
        for (var i = 0; i < 30; i++)
        {
            panels[i] = i / 6;
            // The last panel's night was three times as rough as the others'.
            guiding[i] = Guided(i) is var calm && panels[i] == 4 ? calm with { RmsTotal = 3f * calm.RmsTotal, Peak = 3f * calm.Peak } : calm;
        }
        guiding[26] = new GuidingStats(5f, 4f, 4f, Peak: 12f, SampleCount: 40);
        FrameQualityFilter.Filter(metrics, Sigma, guiding: guiding).Reasons[24..].ShouldAllBe(static reason => reason == FrameRejectReason.GuidingTooPoor, "premise: as one sky the panel goes");

        var reasons = FrameQualityFilter.Filter(metrics, Sigma, guiding: guiding, panels: panels).Reasons;

        reasons.Index().Where(static each => each.Item != FrameRejectReason.Kept).ShouldBe([(26, FrameRejectReason.GuidingTooPoor)]);
    }

    /// <summary>
    /// A panel of a gusty night is judged by its own gusts, not by the calm of the night beside it. Its peaks run from 0.5 to 3.5 arcsec here, and none is one to leave out; the one of 12 is. Each
    /// panel's line is told in its own arcseconds, and a panel without guiding has none.
    /// </summary>
    [Fact]
    public void AGustyPanelIsJudgedByItsOwnNight()
    {
        var guiding = new GuidingStats?[66];
        for (var i = 0; i < 30; i++)
        {
            guiding[i] = Guided(i);
            var peak = i == 15 ? 12f : 0.5f + (3f * i / 29f);
            guiding[30 + i] = new GuidingStats(peak / 2f, peak / 2f, peak / 2f, peak, SampleCount: 40);
        }

        var result = FrameQualityFilter.Filter(Metrics(66), Sigma, guiding: guiding, panels: [.. Enumerable.Range(0, 66).Select(static i => i / 30)]);

        result.Reasons.Index().Where(static each => each.Item != FrameRejectReason.Kept).ShouldBe([(45, FrameRejectReason.GuidingTooPoor)]);
        var limits = result.LimitsOfPanels.ShouldNotBeNull();
        limits[0].GuidingAbove.ShouldBeInRange(1.24f, 3f, "over the calm night's largest peak");
        limits[1].GuidingAbove.ShouldBeInRange(3.5f, 12f);
        limits[2].GuidingDrawn.ShouldBeFalse();
        limits[1].InWords().ShouldEndWith(FormattableString.Invariant($" stars, guide peak over {limits[1].GuidingAbove:F2} arcsec"));
        limits[2].InWords().ShouldEndWith(" stars");
    }

    /// <summary>A panel that states no guiding is not judged by it, whatever the others were guided like.</summary>
    [Fact]
    public void AnUnguidedPanelIsNotJudgedByItsGuiding()
    {
        var guiding = new GuidingStats?[18];
        for (var i = 0; i < 12; i++) guiding[i] = Guided(i);
        guiding[13] = new GuidingStats(9f, 9f, 9f, Peak: 30f, SampleCount: 40);

        var result = FrameQualityFilter.Filter(Metrics(18), Sigma, guiding: guiding, panels: [.. Enumerable.Range(0, 18).Select(static i => i / 6)]);

        result.KeptCount.ShouldBe(18);
        result.Limits.GuidingDrawn.ShouldBeTrue();
    }

    [Fact]
    public void GustyFramePastTheLineIsLeftOutWithItsOwnReason()
    {
        var metrics = Metrics(20);
        var guiding = GuidedSession(20);
        guiding[7] = new GuidingStats(0.6f, 0.4f, 0.4f, Peak: 6f, SampleCount: 40);

        var result = FrameQualityFilter.Filter(metrics, Sigma, guiding: guiding);

        result.Reasons[7].ShouldBe(FrameRejectReason.GuidingTooPoor);
        result.KeptCount.ShouldBe(19);
        result.Limits.GuidingDrawn.ShouldBeTrue();
        result.Limits.GuidingIsPeak.ShouldBeTrue();
        result.Limits.GuidingAbove.ShouldBeLessThan(6f);
    }

    /// <summary>Where every light was guided alike one goes for a tenth more, and not for less.</summary>
    [Theory]
    [InlineData(1.09f, FrameRejectReason.Kept)]
    [InlineData(1.11f, FrameRejectReason.GuidingTooPoor)]
    public void WhereAllWereGuidedAlikeALightGoesForATenthMore(float times, FrameRejectReason expected)
    {
        var guiding = new GuidingStats?[20];
        for (var i = 0; i < 20; i++) guiding[i] = new GuidingStats(0.5f, 0.35f, 0.35f, Peak: i == 7 ? 1.5f * times : 1.5f, SampleCount: 40);

        FrameQualityFilter.Filter(Metrics(20), Sigma, guiding: guiding).Reasons[7].ShouldBe(expected);
    }

    [Fact]
    public void WithNoPeakCardsTheLineFallsBackToTheRms()
    {
        var metrics = Metrics(20);
        var guiding = new GuidingStats?[20];
        for (var i = 0; i < 20; i++)
        {
            var rms = 0.5f + (i % 5) * 0.03f;
            guiding[i] = new GuidingStats(rms, rms, rms, float.NaN, 40);
        }
        guiding[3] = new GuidingStats(4f, 3f, 3f, float.NaN, 40);

        var result = FrameQualityFilter.Filter(metrics, Sigma, guiding: guiding);

        result.Limits.GuidingIsPeak.ShouldBeFalse();
        result.Reasons[3].ShouldBe(FrameRejectReason.GuidingTooPoor);
        result.KeptCount.ShouldBe(19);
    }

    [Fact]
    public void AnUnguidedSessionDrawsNoLineAndRejectsNothingForGuiding()
    {
        var metrics = Metrics(20);

        var result = FrameQualityFilter.Filter(metrics, Sigma, guiding: new GuidingStats?[20]);

        result.Limits.GuidingDrawn.ShouldBeFalse();
        result.Limits.GuidingAbove.ShouldBe(float.NaN);
        result.KeptCount.ShouldBe(20);
        result.Reasons.ShouldAllBe(r => r == FrameRejectReason.Kept);
    }

    [Fact]
    public void ACallerWithNoGuidingDrawsNoLine()
    {
        var result = FrameQualityFilter.Filter(Metrics(20), Sigma);

        result.Limits.GuidingDrawn.ShouldBeFalse();
        result.KeptCount.ShouldBe(20);
    }

    [Fact]
    public void AFrameWithAbsentCardsInAGuidedSessionIsKeptAsUnknown()
    {
        var metrics = Metrics(20);
        var guiding = GuidedSession(20);
        guiding[5] = null;

        var result = FrameQualityFilter.Filter(metrics, Sigma, guiding: guiding);

        result.Limits.GuidingDrawn.ShouldBeTrue();
        result.Reasons[5].ShouldBe(FrameRejectReason.Kept);
        result.KeptCount.ShouldBe(20);
    }

    [Fact]
    public void ATwoSampleGuidenIsNotJudged()
    {
        var metrics = Metrics(20);
        var guiding = GuidedSession(20);
        // Far past the line, but over two samples: says nothing about the exposure.
        guiding[9] = new GuidingStats(9f, 9f, 9f, Peak: 30f, SampleCount: 2);

        var result = FrameQualityFilter.Filter(metrics, Sigma, guiding: guiding);

        result.Reasons[9].ShouldBe(FrameRejectReason.Kept);
        result.KeptCount.ShouldBe(20);
    }

    [Fact]
    public void FewerThanFourJudgedLightsDrawNoLine()
    {
        var metrics = Metrics(20);
        var guiding = new GuidingStats?[20];
        for (var i = 0; i < 3; i++) guiding[i] = Guided(i);

        var result = FrameQualityFilter.Filter(metrics, Sigma, guiding: guiding);

        result.Limits.GuidingDrawn.ShouldBeFalse();
        result.KeptCount.ShouldBe(20);
    }

    [Fact]
    public void TheReasonIsItsOwnFlagBesideTheOthers()
    {
        var metrics = Metrics(20);
        metrics[2] = new FrameMetrics(9f, 9f, 0.3f, StarCount: 1000);
        var guiding = GuidedSession(20);
        guiding[2] = new GuidingStats(0.6f, 0.4f, 0.4f, Peak: 6f, SampleCount: 40);

        var result = FrameQualityFilter.Filter(metrics, Sigma, guiding: guiding);

        result.Reasons[2].ShouldBe(FrameRejectReason.HfdTooBroad | FrameRejectReason.GuidingTooPoor);
    }
}
