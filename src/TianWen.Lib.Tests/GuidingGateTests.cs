using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The stacker's guiding line (#450): each light is judged on the guiding of its own exposure beside
/// HFD, ellipticity and star count. In-memory metrics, no files.
/// </summary>
[Collection("Imaging")]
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
