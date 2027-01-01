using System;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>Which frames of a stack have no part in a block of the picture, because their sky stands too far off the others' there (#2815).</summary>
public class SkyClipTests
{
    private const int Count = 10;

    /// <summary>Two blocks beside each other, 32 px a side.</summary>
    private static readonly BlockGrid Grid = BlockGrid.For(64, 32, 32);

    [Theory]
    [InlineData(-12f)]
    [InlineData(12f)]
    public void AFrameIsLeftOutOfTheBlockWhereItStandsOffAndOfNoOther(float off)
    {
        var clip = Of(f => (f == 7 ? off : 0.1f * f, 0.1f * f)).ShouldNotBeNull();

        for (var f = 0; f < Count; f++)
        {
            clip.Touches(f).ShouldBe(f == 7);
            clip.LeavesOut(f, 0, 31, 5).ShouldBe(f == 7);
            clip.LeavesOut(f, 0, 32, 5).ShouldBeFalse();
        }
        // A drop that lands in the last column of that block reaches the first of the next one.
        ((int X, int Y)[] places, bool[] beside) = ([(0, 0), (31, 31), (32, 5), (33, 5), (63, 31)], [true, true, true, false, false]);
        places.Select(place => clip.LeavesOutBeside(0, place.X, place.Y)).ShouldBe(beside);
    }

    /// <summary>
    /// A night in two parts keeps both where the pixels' noise reaches from one to the other, as the clip does. The larger part's skies agree, and by
    /// themselves have no spread that could hold the smaller one.
    /// </summary>
    [Theory]
    [InlineData(5f, false)]
    [InlineData(20f, true)]
    public void ANightInTwoPartsKeepsBothWhileTheirPixelsMeet(float apart, bool leftOut)
        => (Of(f => (f < 6 ? 0f : apart, 0f)) is not null).ShouldBe(leftOut);

    /// <summary>Of frames without noise that agree to the last bit, one that does not is off.</summary>
    [Fact]
    public void AFrameStandsOffOthersThatAgreeToTheLastBit()
    {
        Of(static f => (f == 7 ? 0.01f : 0f, 0f), noise: 0f).ShouldNotBeNull().Touches(7).ShouldBeTrue();
        Of(static _ => (0f, 0f), noise: 0f).ShouldBeNull();
    }

    /// <summary>A sky that falls evenly through the night has no frame that stands off it, however far it falls.</summary>
    [Fact]
    public void ASkyThatFallsEvenlyKeepsEveryFrame() => Of(static f => (-30f * f, 4f * f)).ShouldBeNull();

    /// <summary>Under five frames nothing is clipped, in a block as in a stack: a frame counts only where it was read.</summary>
    [Fact]
    public void ABlockThatFewFramesReadLeavesNoneOut()
    {
        Of(static f => (f == 0 ? -12f : 0f, 0f), static f => f < 5).ShouldNotBeNull();
        Of(static f => (f == 0 ? -12f : 0f, 0f), static f => f < 4).ShouldBeNull();
    }

    /// <summary>At the picture's edge a pixel can have samples of such frames alone, and a stack that dropped those too would have a hole there.</summary>
    [Fact]
    public void APixelThatOnlySuchFramesReachKeepsThem()
    {
        var clip = Of(static f => (f is 2 or 5 ? -12f : 0f, 0f)).ShouldNotBeNull();
        float[] all = [.. Enumerable.Range(0, Count).Select(static f => (float)f)];
        float[] edge = [.. all.Select(static v => v is 2 or 5 ? v : float.NaN)];

        clip.LeaveOut(all, 0, 0, 0).ShouldBe(2);
        clip.LeaveOut(edge, 0, 0, 0).ShouldBe(0);

        for (var f = 0; f < Count; f++)
        {
            float.IsNaN(all[f]).ShouldBe(f is 2 or 5, $"frame {f} in the middle");
            float.IsNaN(edge[f]).ShouldBe(f is not (2 or 5), $"frame {f} at the edge");
        }
    }

    /// <summary>Ten frames whose skies stand at <paramref name="skies"/> in the two blocks, whose pixels have <paramref name="noise"/>; the first block
    /// is <paramref name="read"/> or not.</summary>
    private static SkyClip? Of(Func<int, (float First, float Second)> skies, Func<int, bool>? read = null, float noise = 1f)
        => SkyClip.Of([.. Enumerable.Range(0, Count).Select(f => new SkyReading([[skies(f).First, skies(f).Second]], [[read?.Invoke(f) is false ? float.NaN : noise, noise]]))], Grid, 3f, 3f);
}
