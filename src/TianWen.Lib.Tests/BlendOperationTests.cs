using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Blend comet onto the stars (#2568): the starless comet's light above its own sky, placed on the stars where the two plates' origins on
/// their comet stack's reference frame put it, never aligned on stars.
/// </summary>
public sealed class BlendOperationTests
{
    private const int W = 40;
    private const int H = 30;

    // A flat plate at the sky level given, saying where it sits; with a comet, a 3x3 core of light above the sky at (cx, cy).
    private static Image Plate(float sky, int originX, int originY, string reference = "ref.fits", (int X, int Y, float Light)? comet = null)
    {
        var plane = new float[H, W];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                plane[y, x] = sky;
            }
        }

        if (comet is { } core)
        {
            for (var y = core.Y - 1; y <= core.Y + 1; y++)
            {
                for (var x = core.X - 1; x <= core.X + 1; x++)
                {
                    plane[y, x] = sky + core.Light;
                }
            }
        }

        return new Image([plane], BitDepth.Float32, 1f, 0f, 0f,
            new ImageMeta { Alignment = new AlignmentProvenance("Comet", CanvasOriginX: originX, CanvasOriginY: originY, ReferenceFrame: reference) });
    }

    [Fact]
    public void TheCometLandsWhereTheTwoOriginsPutItAboveItsOwnSkyAndNowhereElse()
    {
        // The comet plate's pixel (0, 0) is 5 px right of and 3 px below the stars' (origins 15,23 against 10,20).
        var stars = Plate(sky: 0.10f, originX: 10, originY: 20);
        var comet = Plate(sky: 0.30f, originX: 15, originY: 23, comet: (12, 8, 0.3f));

        var blended = BlendOperation.Blend(stars, comet, gain: 1f, out var said).ShouldNotBeNull(said);

        blended[0, 8 + 3, 12 + 5].ShouldBe(0.10f + 0.10f, 1e-6f, "the core lands 5 right and 3 down: its 0.3 above its own 0.30 sky, on the stars' scale (0.10 / 0.30)");
        blended[0, 8, 12].ShouldBe(0.10f, 1e-6f, "where the core sits on the comet plate is not where it lands on the stars");
        blended[0, 0, 0].ShouldBe(0.10f, 1e-6f, "the comet's sky is not added: only what stands above it");
        blended.ImageMeta.Alignment.ShouldNotBeNull().CanvasOriginX.ShouldBe(10, "the result is the stars plate, where it sits");
        said.ShouldContain("(5, 3)");
    }

    [Fact]
    public void TheGainScalesTheCometsLight()
    {
        var blended = BlendOperation.Blend(Plate(0.1f, 0, 0), Plate(0.3f, 0, 0, comet: (10, 10, 0.2f)), gain: 0.5f, out var said).ShouldNotBeNull(said);
        blended[0, 10, 10].ShouldBe(0.1f + (0.5f * 0.2f / 3f), 1e-6f, "half the light, on the stars' scale");
    }

    [Fact]
    public void TwoPlatesOnDifferentScalesAreRelatedBytheirSkies()
    {
        // The comet layer drizzled (sky 0.0145), the stars not (sky 0.5): a light of 0.0145 above its sky is as bright as the stars' sky.
        var blended = BlendOperation.Blend(Plate(0.5f, 0, 0), Plate(0.0145f, 0, 0, comet: (10, 10, 0.0145f)), gain: 1f, out var said).ShouldNotBeNull(said);
        blended[0, 10, 10].ShouldBe(1.0f, 1e-4f, "the ratio of the skies, never an assumed 1");
    }

    [Fact]
    public void TheNoiseOfTheCometsSkyIsNotAddedButItsLightIs()
    {
        var rng = new System.Random(7);
        var plane = new float[H, W];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                plane[y, x] = 0.30f + ((float)(rng.NextDouble() - 0.5) * 0.02f);
            }
        }

        plane[15, 20] += 0.5f;
        var comet = new Image([plane], BitDepth.Float32, 1f, 0f, 0f, Plate(0.3f, 0, 0).ImageMeta);
        var stars = Plate(0.30f, 0, 0);

        var blended = BlendOperation.Blend(stars, comet, 1f, out var said).ShouldNotBeNull(said);

        blended[0, 15, 20].ShouldBeGreaterThan(0.75f, "the comet's light stands well clear of the noise");
        // About half the plate is above its median, but within the noise: the ramp lets at most a sliver of the tail through.
        var mostLifted = 0f;
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                if ((y, x) != (15, 20))
                {
                    mostLifted = System.MathF.Max(mostLifted, blended[0, y, x] - 0.30f);
                }
            }
        }

        mostLifted.ShouldBeLessThan(0.002f,"the noise of the sky is not added over the overlap");
    }

    [Fact]
    public void ACometWithNoLightIsRefusedAsSuchAndAColourCometCountsEveryChannel()
    {
        BlendOperation.Blend(Plate(0.1f, 0, 0), Plate(0.3f, 0, 0), 1f, out var said).ShouldBeNull();
        said.ShouldContain("holds no light");

        var starsColour = new Image([Plate(0.1f, 0, 0)[0, 0, 0] is var _ ? new float[H, W] : null!, new float[H, W]], BitDepth.Float32, 1f, 0f, 0f, Plate(0.1f, 0, 0).ImageMeta);
        var cometG = new float[H, W];
        cometG[5, 5] = 0.4f;
        var cometColour = new Image([new float[H, W], cometG], BitDepth.Float32, 1f, 0f, 0f, Plate(0.1f, 0, 0).ImageMeta);
        BlendOperation.Blend(starsColour, cometColour, 1f, out said).ShouldNotBeNull(said);
    }

    [Fact]
    public void APlateThatDoesNotSayWhereItSitsOrIsOfAnotherStackIsRefusedInWords()
    {
        var unplaced = new Image([new float[H, W]], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
        BlendOperation.Blend(unplaced, Plate(0.3f, 0, 0), 1f, out var said).ShouldBeNull();
        said.ShouldContain("stars plate does not say where it sits");

        BlendOperation.Blend(Plate(0.1f, 0, 0), Plate(0.3f, 0, 0, reference: "other.fits"), 1f, out said).ShouldBeNull();
        said.ShouldContain("different stacks");

        BlendOperation.Blend(Plate(0.1f, 0, 0), Plate(0.3f, 500, 0, comet: (10, 10, 0.2f)), 1f, out said).ShouldBeNull();
        said.ShouldContain("no pixel of the comet lands on the stars");
    }
}
