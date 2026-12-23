using System;
using Shouldly;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>When the telescopes of a rig are dithered, and which lights under way that waits for.</summary>
public class DitherDecisionTests
{
    private static DitherDecision.Telescope Landed(int frames, int nextSec) => new(frames, null, TimeSpan.FromSeconds(nextSec));

    private static DitherDecision.Telescope UnderWay(int frames, int leftSec, int nextSec)
        => new(frames, TimeSpan.FromSeconds(leftSec), TimeSpan.FromSeconds(nextSec));

    [Theory]
    [InlineData(30, -7, true)] // equal subs, the other only being read out
    [InlineData(30, 1, true)] // a sub a second longer
    [InlineData(30, 9, true)]
    [InlineData(30, 10, false)]
    [InlineData(120, 53, false)] // 120 s beside 180 s: under half is left, as the landed light was noticed some seconds after its shutter closed
    [InlineData(60, 113, false)] // 60 s beside 180 s
    [InlineData(300, 53, true)] // beside 120 s, a ladder's step from 60 s to 300 s: the light that would start is the long one
    [InlineData(60, 53, false)] // and its step back
    public void AFirstLightIsWaitedForWithLessThanAThirdOfTheNextOneToGo(int nextSec, int leftSec, bool due)
        => DitherDecision.IsDue([Landed(1, nextSec), UnderWay(0, leftSec, 120)], everyNthFrame: 1).ShouldBe(due);

    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(2, 3, false)]
    [InlineData(3, 3, true)]
    public void ADitherIsDueOnceATelescopeHasLandedItsFrames(int landed, int everyNthFrame, bool due)
        => DitherDecision.IsDue([Landed(landed, 60)], everyNthFrame).ShouldBe(due);

    [Fact]
    public void ALightAfterItsTelescopesFirstIsWaitedForHoweverLongItHasToGo()
        => DitherDecision.IsDue([Landed(3, 60), UnderWay(2, 50, 60)], everyNthFrame: 3).ShouldBeTrue();

    [Fact]
    public void ATelescopeWithNothingUnderWayHoldsNothingUp()
        => DitherDecision.IsDue([Landed(1, 60), Landed(0, 60)], everyNthFrame: 1).ShouldBeTrue("a camera that hangs must not stop the others");

    [Theory]
    [InlineData(300, true)] // the late telescope would wait for the 300 s light too
    [InlineData(120, false)]
    public void TheLongestOfTheLightsThatWouldStartDecides(int otherNextSec, bool due)
        => DitherDecision.IsDue([Landed(2, 30), Landed(1, otherNextSec), UnderWay(0, 53, 180)], everyNthFrame: 1).ShouldBe(due);

    [Fact]
    public void ATelescopeOnItsSecondLightStartsNone()
        => DitherDecision.IsDue([UnderWay(1, 20, 600), Landed(1, 30), UnderWay(0, 15, 60)], everyNthFrame: 1).ShouldBeFalse();
}
