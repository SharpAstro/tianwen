using System;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The masked finish (<see cref="StretchUniforms.FinishContrast"/>, <see cref="StretchUniforms.FinishSaturation"/>): the
/// Affinity masked contrast boost and saturation as ONE stage of the stretch, which the viewer's Tone popover, the CLI's
/// <c>image render --contrast-boost --saturation</c> and the stacking preview all run (<see cref="Image.ApplyFinish"/> on the
/// CPU, <c>applyFinish</c> in <c>image.frag</c>). It leaves the sky and the star cores alone and works on the signal between.
/// </summary>
public class StretchFinishTests
{
    private static readonly (float R, float G, float B) Rec709 = (0.2126f, 0.7152f, 0.0722f);
    private const float Background = 0.1f;

    [Fact]
    public void TheMaskIsZeroOnTheSkyAndOnWhiteAndFullOnTheSignalBetween()
    {
        Image.FinishMask(0.05f, Background).ShouldBe(0f, "below the background");
        Image.FinishMask(Background, Background).ShouldBe(0f, "at the background");
        Image.FinishMask(0.5f, Background).ShouldBe(1f, "a quarter of the way to white and beyond");
        Image.FinishMask(1f, Background).ShouldBe(0f, "white: a star core");
        Image.FinishMask(0.9f, Background).ShouldBe(0.5f, 1e-5f, "easing back over the last fifth");
    }

    [Fact]
    public void ContrastSeparatesTheSignalAgainstTheBackgroundAndKeepsItsColour()
    {
        // Two grey levels either side of the middle of [background, white]: contrast moves them apart.
        var (dr, dg, db) = (0.35f, 0.35f, 0.35f);
        var (br, bg, bb) = (0.75f, 0.75f, 0.75f);
        Image.ApplyFinish(ref dr, ref dg, ref db, contrast: 1f, saturation: 1f, Background, Rec709);
        Image.ApplyFinish(ref br, ref bg, ref bb, contrast: 1f, saturation: 1f, Background, Rec709);
        dr.ShouldBeLessThan(0.35f, "the darker signal goes down");
        br.ShouldBeGreaterThan(0.75f, "the brighter goes up");

        // A coloured pixel keeps its hue: its channels scale together.
        var (r, g, b) = (0.6f, 0.45f, 0.3f);
        Image.ApplyFinish(ref r, ref g, ref b, contrast: 0.5f, saturation: 1f, Background, Rec709);
        (r / g).ShouldBe(0.6f / 0.45f, 1e-4f);
        (g / b).ShouldBe(0.45f / 0.3f, 1e-4f);
    }

    [Fact]
    public void SaturationWidensTheSignalsColourAndLeavesTheSkyGrey()
    {
        var (r, g, b) = (0.6f, 0.45f, 0.3f);
        Image.ApplyFinish(ref r, ref g, ref b, contrast: 0f, saturation: 1.5f, Background, Rec709);
        (r - b).ShouldBeGreaterThan(0.6f - 0.3f);

        // A slightly tinted sky pixel at the background: the mask is zero, so its noise takes no colour.
        var (sr, sg, sb) = (0.105f, 0.1f, 0.085f);
        Image.ApplyFinish(ref sr, ref sg, ref sb, contrast: 1f, saturation: 2f, Background, Rec709);
        (sr, sg, sb).ShouldBe((0.105f, 0.1f, 0.085f));
    }

    [Fact]
    public void AnIdentityFinishChangesNothing()
    {
        new StretchUniforms().HasFinish.ShouldBeFalse("default: contrast 0, saturation 1");
        var (r, g, b) = (0.6f, 0.45f, 0.3f);
        Image.ApplyFinish(ref r, ref g, ref b, contrast: 0f, saturation: 1f, Background, Rec709);
        (r, g, b).ShouldBe((0.6f, 0.45f, 0.3f));
    }

    [Fact]
    public void TheCpuRenderAppliesTheFinishFromTheUniforms()
    {
        // A linear passthrough (StretchMode.None, normFactor 1): the render's input IS the display value, so the finish
        // is the only stage that moves it.
        var image = new Image([Plane(0.6f), Plane(0.45f), Plane(0.3f)], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
        var plain = new StretchUniforms(StretchMode.None, 1f, default, default, default, (1f, 1f, 1f), (1f, 1f, 1f));
        var finished = plain with { FinishSaturation = 1.5f, FinishContrast = 0.5f };

        var before = new byte[4 * 4 * 4];
        var after = new byte[4 * 4 * 4];
        image.RenderStretchedRgba(plain, before, curvesMidpoint: Background);
        image.RenderStretchedRgba(finished, after, curvesMidpoint: Background);

        (after[0] - after[2]).ShouldBeGreaterThan(before[0] - before[2], "the finish reached the pixels");
    }

    /// <summary>
    /// A bright colour that more saturation drives past white is drawn as bright as it was, with as much of its colour as there is room for at that brightness (<see cref="Image.ClipKeepingLuminance"/>, #2627). Until
    /// 2027-01-01 it was scaled down by its strongest channel, so it came out darker, and only in a saved picture: on the screen that channel alone was cut off.
    /// </summary>
    [Theory]
    [InlineData(0.95f, 0.5f, 0.3f)] // a knot of hydrogen
    [InlineData(0.35f, 0.55f, 0.95f)] // a blue star
    public void AColourDrivenPastWhiteKeepsItsBrightness(float red, float green, float blue)
    {
        var image = new Image([Plane(red), Plane(green), Plane(blue)], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
        var twiceAsColourful = new StretchUniforms(StretchMode.None, 1f, default, default, default, (1f, 1f, 1f), (1f, 1f, 1f)) with { FinishSaturation = 2f };

        var drawn = new ushort[4 * 4 * 4];
        image.RenderStretchedRgba16(twiceAsColourful, drawn, curvesMidpoint: Background);

        var (r, g, b) = (drawn[0] / 65535f, drawn[1] / 65535f, drawn[2] / 65535f);
        MathF.Max(r, b).ShouldBe(1f, 1e-3f, "the strongest channel stands at the top");
        Luma(r, g, b).ShouldBe(Luma(red, green, blue), 1e-3f);

        // With the stars apart it is clipped before they are screened over it, so under a plate that holds no star it looks the same.
        var beneathNoStar = new ushort[drawn.Length];
        var noStar = new ScreenedStars(new Image([Plane(0f), Plane(0f), Plane(0f)], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta()), Beta: 20f, Saturation: 1f);
        image.RenderStretchedRgba16(twiceAsColourful, beneathNoStar, curvesMidpoint: Background, starScreen: noStar);
        beneathNoStar.AsSpan().SequenceEqual(drawn).ShouldBeTrue();

        static float Luma(float r, float g, float b) => (Rec709.R * r) + (Rec709.G * g) + (Rec709.B * b);
    }

    /// <summary>The step <c>saturate</c> gives a file the colours that the Tone popover shows (<see cref="Image.SaturateSignal"/>), those too that are stronger than there is room for.</summary>
    [Theory]
    [InlineData(0.5f)]
    [InlineData(1.6f)]
    [InlineData(4f)]
    public void TheStepGivesTheColoursThatTheDialShows(float saturation)
    {
        // Eight steps of red, of green and of blue, each with each.
        const int width = 32;
        const int height = 16;
        var planes = new[] { new float[height, width], new float[height, width], new float[height, width] };
        for (var i = 0; i < width * height; i++)
        {
            var (y, x) = (i / width, i % width);
            (planes[0][y, x], planes[1][y, x], planes[2][y, x]) = (i % 8 / 7f, i / 8 % 8 / 7f, i / 64 / 7f);
        }

        var image = new Image(planes, BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
        var step = image.SaturateSignal(saturation, Background);
        var drawn = new ushort[width * height * 4];
        image.RenderStretchedRgba16(new StretchUniforms(StretchMode.None, 1f, default, default, default, (1f, 1f, 1f), (1f, 1f, 1f)) with { FinishSaturation = saturation }, drawn,
            curvesMidpoint: Background);

        var most = 0f;
        for (var i = 0; i < width * height; i++)
        {
            for (var c = 0; c < 3; c++)
            {
                most = MathF.Max(most, MathF.Abs(step[c, i / width, i % width] - (drawn[(i * 4) + c] / 65535f)));
            }
        }
        most.ShouldBeLessThan(2e-5f);
    }

    [Fact]
    public void AHeadlessBoostOverOneIsTheFullCurve()
    {
        MaskedBoostOptions.ToFinishContrast(1.5f).ShouldBe(1f);
        MaskedBoostOptions.ToFinishContrast(0.25f).ShouldBe(0.25f);
    }

    /// <summary>A render skips options that change nothing, and any one of the three changes something.</summary>
    [Theory]
    [InlineData(1f, 0f, 0f, true)]
    [InlineData(1.2f, 0f, 0f, false)]
    [InlineData(1f, 0.3f, 0f, false)]
    [InlineData(1f, 0f, 0.5f, false)]
    public void OptionsThatChangeNothingAreTheIdentity(float saturation, float contrast, float dust, bool isNoOp)
        => new MaskedBoostOptions(saturation, contrast) { DustAmount = dust }.IsNoOp.ShouldBe(isNoOp);

    [Fact]
    public void StretchedImageFromRgba16RoundTripsColourAndMono()
    {
        var rgba = new ushort[2 * 2 * 4];
        for (var i = 0; i < 4; i++)
        {
            rgba[i * 4] = (ushort)(0.6f * 65535f + 0.5f);
            rgba[i * 4 + 1] = (ushort)(0.45f * 65535f + 0.5f);
            rgba[i * 4 + 2] = (ushort)(0.3f * 65535f + 0.5f);
            rgba[i * 4 + 3] = 65535;
        }

        var colour = MasterPreviewRenderer.StretchedImageFromRgba16(rgba, channelCount: 3, 2, 2, new ImageMeta());
        colour.ChannelCount.ShouldBe(3);
        colour[2, 1, 1].ShouldBe(0.3f, 1e-4f);

        var mono = MasterPreviewRenderer.StretchedImageFromRgba16(rgba, channelCount: 1, 2, 2, new ImageMeta());
        mono.ChannelCount.ShouldBe(1);
        mono[0, 0, 0].ShouldBe(0.6f, 1e-4f);
    }

    private static float[,] Plane(float value)
    {
        var plane = new float[4, 4];
        for (var y = 0; y < 4; y++)
        {
            for (var x = 0; x < 4; x++)
            {
                plane[y, x] = value;
            }
        }
        return plane;
    }
}
