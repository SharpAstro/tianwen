using System;
using Shouldly;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>A drawn photo's stripes from pixel row to pixel row are found, sized and named, and nothing else in a photo is taken for them (#2815).</summary>
[Collection("Imaging")]
public class PixelStripesTests(ITestOutputHelper output)
{
    private const int Width = 1024, Height = 768;
    private const float Grain = 0.004f;

    /// <summary>
    /// A pattern a fifth of the grain high, the eta Carinae stack's in red, in one colour of the photo. It stands one way on the left and the other way
    /// on the right, as there: over the whole photo it is nothing.
    /// </summary>
    [Theory]
    [InlineData(0, 0, "red rows")]
    [InlineData(2, 0, "blue rows")]
    [InlineData(0, 1, "red columns")]
    [InlineData(1, 2, "green checkerboard")]
    public void AStripedPhotoIsFoundAndNamed(int channel, int pattern, string named)
    {
        var photo = Draw((c, x, y) => c != channel ? 0f : (x < Width / 2 ? 0.1f : -0.1f) * Grain * (((pattern switch { 0 => y, 1 => x, _ => x + y }) & 1) == 0 ? 1f : -1f));

        var reading = PixelStripes.Measure(photo);

        output.WriteLine(reading.ToString());
        reading.IsStriped.ShouldBeTrue();
        reading.Size.ShouldBe(0.2, 0.02);
        reading.ToString().ShouldEndWith($"({named})");
    }

    /// <summary>A sky that slopes, a nebula, and stars as sharp as one pixel, thousands of them, on every row alike.</summary>
    [Fact]
    public void AGoodPhotoIsNot()
    {
        var stars = new float[Height, Width];
        var rng = new Random(5);
        for (var i = 0; i < 4000; i++)
        {
            stars[rng.Next(Height), rng.Next(Width)] += 0.5f * (float)rng.NextDouble();
        }
        var photo = Draw((_, x, y) => (0.1f * x / Width) + (0.3f * MathF.Exp(-(((x - 400f) * (x - 400f)) + ((y - 300f) * (y - 300f))) / (2f * 60f * 60f))) + stars[y, x]);

        var reading = PixelStripes.Measure(photo);

        output.WriteLine(reading.ToString());
        reading.Size.ShouldBeLessThan(PixelStripes.Bar / 3);
    }

    /// <summary>A canvas ring that no frame covers is left out, a photo of nothing but holes is not read, nor is one of a single colour.</summary>
    [Fact]
    public void WhatCannotBeReadIsNotStriped()
    {
        var ring = Draw((_, x, y) => x < 300 || y < 300 ? float.NaN : 0.2f * Grain * ((y & 1) == 0 ? 0.5f : -0.5f));
        PixelStripes.Measure(ring).Size.ShouldBe(0.2, 0.02);

        var empty = PixelStripes.Measure(Draw(static (_, _, _) => float.NaN));
        empty.IsStriped.ShouldBeFalse();
        empty.ToString().ShouldBe("not read");

        var one = new Image([new float[Height, Width]], BitDepth.Float32, 1f, 0f, 0f, default);
        PixelStripes.Measure(one).IsStriped.ShouldBeFalse();
    }

    private static Image Draw(Func<int, int, int, float> light)
    {
        var rng = new Random(2815);
        var planes = new float[3][,];
        for (var c = 0; c < planes.Length; c++)
        {
            planes[c] = new float[Height, Width];
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    var noise = Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble());
                    planes[c][y, x] = 0.1f + (Grain * (float)noise) + light(c, x, y);
                }
            }
        }
        return new Image(planes, BitDepth.Float32, 1f, 0f, 0f, default);
    }
}
