using System;
using Shouldly;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>A row of a <see cref="BlockSurface"/> is to the bit what the surface says of each of its pixels.</summary>
public class BlockSurfaceRowTests
{
    [Theory]
    [InlineData(1203, 157, 32)]
    [InlineData(640, 480, 64)]
    [InlineData(100, 70, 9)]
    [InlineData(33, 40, 32)] // one column of blocks
    [InlineData(50, 7, 5)]
    public void ARowIsItsPixelsOneByOne(int width, int height, int side)
    {
        var random = new Random(8);
        var grid = BlockGrid.For(width, height, side);
        var values = new float[2][];
        for (var c = 0; c < values.Length; c++)
        {
            values[c] = new float[grid.Blocks];
            foreach (ref var value in values[c].AsSpan())
            {
                value = 1000f + (50f * random.NextSingle());
            }
        }
        var surface = new BlockSurface(values, grid);
        var row = new float[width];
        var planes = new float[][,] { new float[height, width], new float[height, width] };
        planes[1][height / 2, width / 2] = float.NaN;
        surface.AddTo(planes, -0.7f);

        for (var c = 0; c < values.Length; c++)
        {
            for (var y = 0; y < height; y++)
            {
                surface.FillRow(c, y, row);

                for (var x = 0; x < width; x++)
                {
                    row[x].ShouldBe(surface.At(c, x, y), $"channel {c}, ({x}, {y})");
                    planes[c][y, x].ShouldBe(c == 1 && (y, x) == (height / 2, width / 2) ? float.NaN : 0f + (-0.7f * surface.At(c, x, y)), $"the plane, channel {c}, ({x}, {y})");
                }
            }
        }
    }
}
