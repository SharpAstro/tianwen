using Shouldly;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The gain rough focus looks for stars at. It was worked out from the lowest gain twice over and never from the highest, so on a camera whose gain starts at
/// 0 the "high gain" was 0, and an unlucky range asked for one below the lowest.
/// </summary>
public sealed class RoughFocusGainTests
{
    [Theory]
    [InlineData(0, 0, 570, 427)]
    [InlineData(120, 0, 570, 427)]
    [InlineData(100, 100, 500, 400)]
    [InlineData(500, 0, 570, 500)] // already higher
    [InlineData(570, 0, 570, 570)]
    public void ItIsThreeQuartersUpTheRangeAndNeverLowerThanTheGainInUse(short present, short lowest, short highest, short expected)
        => Session.RoughFocusGain(present, lowest, highest).ShouldBe(expected);

    /// <summary>A gain that cannot be put back afterwards is left alone.</summary>
    [Theory]
    [InlineData(-1, 0, 570)] // the camera does not say what it is at
    [InlineData(100, short.MinValue, 570)] // nor where its range begins
    [InlineData(0, 0, 0)] // or it has none
    public void WithoutAKnownRangeOrGainNothingIsChanged(short present, short lowest, short highest)
        => Session.RoughFocusGain(present, lowest, highest).ShouldBeNull();
}
