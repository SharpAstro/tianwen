using System.Linq;
using Shouldly;
using TianWen.Lib.Tests.Helpers;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The 8-bit and the 16-bit CPU stretched renders (<c>Image.RenderStretchedRgba</c>, <c>Image.RenderStretchedRgba16</c>) differ
/// only in how they quantise the same stretched pixel, so every 8-bit component must equal its 16-bit component divided by 257,
/// alpha included (#2734).
/// </summary>
/// <remarks>
/// Exact equality is sound: for every float32 f in [0, 1], <c>(ushort)(f * 65535f) / 257 == (byte)(f * 255f)</c>, checked
/// exhaustively over all 1,065,353,217 such floats when this flight was planned (2026-12-13). A NaN quantises to 0 in both.
/// </remarks>
public class StretchRenderAgreementTests
{
    public static TheoryData<string> CaseNames => [.. StretchRenderCases.Names];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void TheEightBitRenderIsTheSixteenBitRenderDividedBy257(string name)
    {
        var c = StretchRenderCases.Get(name);
        var rgba8 = c.Render8();
        var rgba16 = c.Render16();

        rgba8.Length.ShouldBe(rgba16.Length);
        for (var k = 0; k < rgba8.Length; k++)
        {
            rgba8[k].ShouldBe((byte)(rgba16[k] / 257), $"{name}: component {k}");
        }
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void EveryCaseReallyExercisesItsStage(string name)
    {
        var c = StretchRenderCases.Get(name);
        var on = c.Render16();
        var off = c.StageOff().Render16();

        if (c.StageIgnored)
        {
            on.ShouldBe(off, $"{name}: the stage must change nothing");
        }
        else
        {
            on.SequenceEqual(off).ShouldBeFalse($"{name}: switching its stage off must change the output");
        }
    }
}
