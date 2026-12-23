using System;
using Shouldly;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>Whether a telescope that has its frames for a dither waits for another's light or starts one more of its own.</summary>
public class DitherWaitRuleTests
{
    [Theory]
    [InlineData(-7, 30, false)] // equal subs, the other only reading out
    [InlineData(1, 30, false)] // a sub a second longer
    [InlineData(15, 30, true)] // half a sub left: subs of 2 to 3
    [InlineData(29, 30, true)] // a sub twice as long, seen just after this one's light landed
    public void AnotherLightIsStartedOnlyWhereTheOtherFrameHasLongToGo(int leftSec, int landedSubSec, bool startsAnother)
        => Session.IsWorthStartingAnotherBeside(TimeSpan.FromSeconds(leftSec), TimeSpan.FromSeconds(landedSubSec)).ShouldBe(startsAnother);
}
