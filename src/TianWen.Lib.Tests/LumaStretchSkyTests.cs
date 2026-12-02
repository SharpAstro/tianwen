using System;
using Shouldly;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The Luma curve is placed on the sky as the pixel path carries it: through each channel's own background neutralisation
/// and white balance, then weighted into a luminance.
/// </summary>
public class LumaStretchSkyTests
{
    [Fact]
    public void ANeutralSkyUnderAColouredBalanceStaysAGreySkyInLuma()
    {
        // The unenhanced Sculptor master: a sky the stacker levelled to 0.01056 in every channel, an SPCC triple far from
        // neutral, and the MinPivot gains that take the balanced sky back to grey. Its pixels reach the curve at 0.0045 in
        // every channel; the curve was solved for 0.00514 (the gains and the balance averaged apart, then multiplied), put
        // its black point above every sky pixel, and the sky rendered black.
        var sky = 0.01056f;
        var stats = new[] { new ChannelStretchStats(0f, sky, 3e-4f), new ChannelStretchStats(0f, sky, 3e-4f), new ChannelStretchStats(0f, sky, 3e-4f) };
        var luma = new ChannelStretchStats(0f, sky, 3e-4f);
        var wb = (0.424f, 1f, 1.4066f);
        var bn = BackgroundNeutralization.ComputeGains([sky, sky, sky], BackgroundNeutralizationMethod.MinPivot, wb);

        var u = StretchSolver.ComputeStretchUniforms(StretchMode.Luma, StretchParameters.Default, stats, luma, 1f,
            whiteBalance: wb, backgroundNeutralization: bn);
        var linked = StretchSolver.ComputeStretchUniforms(StretchMode.Linked, StretchParameters.Default, stats, luma, 1f,
            whiteBalance: wb, backgroundNeutralization: bn);

        var (r, g, b) = Image.StretchLumaPixelCpu(sky, sky, sky, u);
        var linkedSky = Image.StretchChannelCpu(sky, 1, linked);

        g.ShouldBe(linkedSky, 0.02f, "the sky lands where the Linked stretch puts the same sky");
        r.ShouldBe(g, 0.01f, "a grey sky stays grey");
        b.ShouldBe(g, 0.01f, "a grey sky stays grey");
    }

    private static StretchUniforms LumaOverASky(float sky)
    {
        var stats = new[] { new ChannelStretchStats(0f, sky, 3e-4f), new ChannelStretchStats(0f, sky, 3e-4f), new ChannelStretchStats(0f, sky, 3e-4f) };
        return StretchSolver.ComputeStretchUniforms(StretchMode.Luma, StretchParameters.Default, stats, new ChannelStretchStats(0f, sky, 3e-4f), 1f);
    }

    private static float Drawn((float R, float G, float B) c, in StretchUniforms u)
        => (u.LumaWeights.R * c.R) + (u.LumaWeights.G * c.G) + (u.LumaWeights.B * c.B);

    /// <summary>
    /// A star whose light turns bluer toward its core, as the Eta Carinae master's stars do (#2627): from rim to core it is drawn
    /// no darker at any step, so the core is never a dark hole in a bright ring, past the top included.
    /// </summary>
    [Fact]
    public void AStarBluerAtItsCoreThanItsRimIsDrawnBrighterAllTheWayIn()
    {
        const float sky = 0.01f;
        var u = LumaOverASky(sky);
        var drawn = new float[11];
        for (var i = 0; i <= 10; i++)
        {
            var t = i / 10f;
            var height = 0.02f + (0.2f * t);
            // The rim is white, the core blue: blue at 1.6 of the white's height, red at 0.55.
            var (cr, cg, cb) = (1f + (t * -0.45f), 1f + (t * -0.15f), 1f + (t * 0.6f));
            drawn[i] = Drawn(Image.StretchLumaPixelCpu(sky + (height * cr), sky + (height * cg), sky + (height * cb), u), u);
        }

        drawn[^1].ShouldBeGreaterThan(0.95f, "the core is past the top: drawn near white, not at its colour's share of it");
        for (var i = 1; i < drawn.Length; i++)
        {
            drawn[i].ShouldBeGreaterThanOrEqualTo(drawn[i - 1] - 1e-4f, $"step {i} toward the core is drawn no darker ({string.Join(", ", drawn)})");
        }
    }

    [Fact]
    public void AColourUnderTheTopKeepsItsHueAndAColourFarPastItIsWhite()
    {
        const float sky = 0.01f;
        var u = LumaOverASky(sky);

        // Faint and blue: no channel near the top, so the one scale keeps every ratio above the black point.
        var (r, b) = (sky + 0.0006f, sky + 0.0015f);
        var faint = Image.StretchLumaPixelCpu(r, sky + 0.0009f, b, u);
        faint.B.ShouldBeLessThan(1f);
        float Above(float x, float pedestal, float gain, float balance) => ((((x * u.NormFactor) - pedestal) * gain) + (1f - gain)) * balance - u.LumaStretch.Shadow;
        var ratio = Above(r, u.Pedestal.R, u.BackgroundNeutralization.R, u.WhiteBalance.R) / Above(b, u.Pedestal.B, u.BackgroundNeutralization.B, u.WhiteBalance.B);
        (faint.R / faint.B).ShouldBe(ratio, 1e-3f, "the hue of a pixel under the top is kept");

        // Far past the top: as bright as the curve takes it (just under 1 here) and nearly white, not blue at its colour's share.
        var far = Image.StretchLumaPixelCpu(sky + 0.5f, sky + 0.6f, sky + 0.9f, u);
        far.R.ShouldBe(1f, 0.01f);
        far.G.ShouldBe(1f, 0.01f);
        far.B.ShouldBe(1f, 0.01f);
    }
}
