using System;
using System.Numerics;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>What a raw frame's photosites say of its sky, block by block (<see cref="LocalSky.Read"/>).</summary>
public class LocalSkyTests
{
    private const int Width = 200, Height = 160;
    private static readonly int[,] Pattern = { { 0, 1 }, { 1, 2 } };

    /// <summary>A photosite without a value, or with an infinite one, says nothing: its block is read from the others.</summary>
    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void APhotositeWithoutANumberSaysNothingOfTheSky(float value)
    {
        var plane = Sky(new Random(12));
        var holes = plane.Copy();
        var random = new Random(3);
        for (var i = 0; i < 300; i++)
        {
            var (x, y) = (random.Next(Width), random.Next(Height));
            (plane[y, x], holes[y, x]) = (value, float.NaN);
        }

        var (read, expected) = (Read(plane), Read(holes));

        for (var place = 0; place < read.Values.Length; place++)
        {
            for (var block = 0; block < read.Grid.Blocks; block++)
            {
                float.IsFinite(read.Values[place][block]).ShouldBeTrue($"place {place}, block {block}");
                read.Values[place][block].ShouldBe(expected.Values[place][block], $"place {place}, block {block}");
                read.Spread[place][block].ShouldBeInRange(12f, 30f, $"place {place}, block {block}");
            }
        }
    }

    private static float[,] Sky(Random random)
    {
        var plane = new float[Height, Width];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                plane[y, x] = 1000f + (0.3f * x) + (20f * (float)(Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Sin(2 * Math.PI * random.NextDouble())));
            }
        }
        return plane;
    }

    private static LocalSky.Readings Read(float[,] plane)
        => LocalSky.Read(new Image([plane], BitDepth.Float32, 65535f, 0f, 0f, default), CfaLevel.Unchanged, Pattern, Matrix3x2.Identity, ChannelShifts.None, Width, Height);
}
