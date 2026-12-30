using System;
using Shouldly;
using TianWen.Lib.Imaging.Sources;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>A row of a <see cref="BackgroundMap"/> is worked out many pixels at a time, and is to the bit what the map says of each pixel by itself.</summary>
public class BackgroundMapRowTests
{
    [Theory]
    [InlineData(640, 200, 64)]
    [InlineData(203, 157, 50)]
    [InlineData(130, 97, 13)]
    [InlineData(70, 300, 64)]
    [InlineData(31, 9, 64)] // one cell
    [InlineData(5, 5, 4)]
    public void ARowIsItsPixelsOneByOne(int width, int height, int block)
    {
        var random = new Random(3);
        var plane = new float[width * height];
        for (var i = 0; i < plane.Length; i++)
        {
            plane[i] = 1000f + (0.3f * (i % width)) - (0.7f * (i / width)) + (60f * random.NextSingle() * (1 + (i % width / 40)));
        }
        var map = BackgroundMap.Estimate(plane, width, height, new BackgroundMapOptions(BlockSize: block));
        var (background, rms) = (new float[width], new float[width]);
        var (wholeBackground, wholeRms) = (new float[width * height], new float[width * height]);
        map.FillBackground(wholeBackground);
        map.FillRms(wholeRms);

        for (var y = 0; y < height; y++)
        {
            map.FillRow(y, background, rms);

            for (var x = 0; x < width; x++)
            {
                (background[x], rms[x]).ShouldBe((map.BackgroundAt(x, y), map.RmsAt(x, y)), $"({x}, {y})");
                (wholeBackground[(y * width) + x], wholeRms[(y * width) + x]).ShouldBe((background[x], rms[x]), $"({x}, {y}) of the plane");
            }
        }
    }
}
