using System;
using Shouldly;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary><see cref="Image.SkySurface"/> (#1974): the sky's level, gradient and patchiness from one tile pass.</summary>
public class SkySurfaceTests
{
    private const int Size = 640;

    private static Image Tilted(float level, float gx, float gy)
    {
        var rng = new Random(1974);
        var plane = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var noise = (float)(rng.NextDouble() - 0.5) * 4f;
                plane[y, x] = level + gx * (x / (float)Size - 0.5f) + gy * (y / (float)Size - 0.5f) + noise;
            }
        }
        return new Image([plane], BitDepth.Float32, 4000f, 0f, 0f, new ImageMeta());
    }

    [Fact]
    public void ATiltedPlaneGivesItsKnownGradientAndLevel()
    {
        var surface = Tilted(1000f, 300f, 400f).SkySurface(0);

        surface.Level.ShouldBe(1000f, 3f);
        surface.GradientStrength.ShouldBe(500f, 10f);
        surface.GradientAngleDeg.ShouldBe(MathF.Atan2(400f, 300f) * 180f / MathF.PI, 1f);
        surface.Patchiness.ShouldBeLessThan(5f);
    }

    [Fact]
    public void TheGradientPointsTowardsTheBrighterSide()
    {
        // Brightening to the left: along -X, 180 degrees. Brightening upwards (smaller rows): -90.
        MathF.Abs(Tilted(1000f, -250f, 0f).SkySurface(0).GradientAngleDeg).ShouldBe(180f, 1f);
        Tilted(1000f, 0f, -250f).SkySurface(0).GradientAngleDeg.ShouldBe(-90f, 1f);
    }

    [Fact]
    public void PatchinessIsTheSameFigureAsSkyPatchiness()
    {
        var image = Tilted(1000f, 120f, -80f);

        image.SkySurface(0).Patchiness.ShouldBe(image.SkyPatchiness(0));
    }

    /// <summary>
    /// A tile is read many pixels at a time and its median looked for near the last tile's. Whatever the tiles hold, a gap, a sky of its own, nothing at all, each one's is that of every other pixel of every
    /// other row in their order: of a mosaic the greens beside the reds.
    /// </summary>
    [Theory]
    [InlineData(SensorType.Monochrome, 0)]
    [InlineData(SensorType.RGGB, 1)]
    public void ATilesMedianIsThatOfItsPixelsInOrder(SensorType sensor, int firstColumn)
    {
        const int width = 333, height = 270, tile = Image.SkyPatchinessTile;
        var random = new Random(12);
        var plane = new float[height, width];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var (across, down) = (x / tile, y / tile);
                // Every tile a little brighter than the last, one in seven a sky of its own, one all of one value, and one without a number.
                plane[y, x] = (across, down) switch
                {
                    (3, 2) => float.NaN,
                    (4, 1) => 700f,
                    _ => 1000f + (3f * across) + (7f * down) + (((down * 5) + across) % 7 == 0 ? 400f : 0f) + (40f * (random.NextSingle() + random.NextSingle() - 1f)) + (90f * ((x + y) % 2)),
                };
                if ((across, down) != (3, 2) && random.Next(60) == 0)
                {
                    plane[y, x] = random.Next(4) switch { 0 => float.PositiveInfinity, 1 => float.NegativeInfinity, 2 => float.NaN, _ => 30_000f };
                }
            }
        }
        var image = new Image([plane], BitDepth.Float32, 65535f, 0f, 0f, new ImageMeta { SensorType = sensor });
        var (medians, us, vs) = (new double[20], new double[20], new double[20]);

        var count = image.SkyTiles(0, medians, us, vs);

        var t = 0;
        for (var down = 0; down < height / tile; down++)
        {
            for (var across = 0; across < width / tile; across++)
            {
                var its = new System.Collections.Generic.List<float>();
                for (var y = down * tile; y < (down + 1) * tile; y += 2)
                {
                    for (var x = (across * tile) + firstColumn; x < (across + 1) * tile; x += 2)
                    {
                        if (float.IsFinite(plane[y, x]))
                        {
                            its.Add(plane[y, x]);
                        }
                    }
                }
                if (its.Count == 0)
                {
                    continue;
                }
                its.Sort();
                medians[t].ShouldBe(its[its.Count / 2], $"tile ({across}, {down})");
                (us[t], vs[t]).ShouldBe((((across + 0.5) / (width / tile)) - 0.5, ((down + 0.5) / (height / tile)) - 0.5));
                t++;
            }
        }
        count.ShouldBe(t);
        t.ShouldBe((width / tile * (height / tile)) - 1, "all but the one without a number");
    }

    [Fact]
    public void AFrameTooSmallToFitHasNoSurface()
    {
        var surface = new Image([new float[100, 100]], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta()).SkySurface(0);

        surface.Level.ShouldBe(float.NaN);
        surface.GradientStrength.ShouldBe(float.NaN);
        surface.GradientAngleDeg.ShouldBe(float.NaN);
        surface.Patchiness.ShouldBe(float.NaN);
    }
}
