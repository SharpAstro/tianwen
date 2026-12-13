using System.Linq;
using Shouldly;
using TianWen.Lib.Tests.Helpers;
using Xunit;

namespace TianWen.Lib.Tests;

// TEMPORARY. Exists only to prove that #2734's refactor (one stretched-pixel kernel under the 8 and 16 bit CPU renders)
// changed no output: the production renders must equal the verbatim pre-change copies in StretchRenderPreKernelOracle byte
// for byte. The next leg of the flight deletes this file and the oracle.
public class StretchRenderPreKernelParityTests
{
    public static TheoryData<string> CaseNames => [.. StretchRenderCases.Names];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void TheRendersEqualThePreKernelCopiesByteForByte(string name)
    {
        var c = StretchRenderCases.Get(name);

        var oracle8 = new byte[c.Image.Width * c.Image.Height * 4];
        StretchRenderPreKernelOracle.Render8(c.Image, c.U, oracle8, c.CurvesBoost, c.CurvesMode, c.Lut, c.Midpoint, c.HdrAmount, c.HdrKnee, c.Stars);
        c.Render8().SequenceEqual(oracle8).ShouldBeTrue($"{name}: 8-bit");

        var oracle16 = new ushort[c.Image.Width * c.Image.Height * 4];
        StretchRenderPreKernelOracle.Render16(c.Image, c.U, oracle16, c.CurvesBoost, c.CurvesMode, c.Lut, c.Midpoint, c.HdrAmount, c.HdrKnee, c.Stars);
        c.Render16().SequenceEqual(oracle16).ShouldBeTrue($"{name}: 16-bit");
    }
}
