using System;
using System.Collections.Generic;
using System.Numerics;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>What a raw frame's photosites say of its sky, block by block (<see cref="LocalSky.Read"/>).</summary>
public class LocalSkyTests(ITestOutputHelper output)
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

    /// <summary>
    /// Which photosites a block has is worked out row by row. So the sky is what the plain loop reads, which asks every photosite of the frame how much of it lies in the block: however the frame
    /// is turned, mirrored, scaled and shifted on the canvas, and wherever the lens puts its red and blue.
    /// </summary>
    [Theory]
    [InlineData(0, 1.0, false, false)]
    [InlineData(0.4, 1.0, false, true)]
    [InlineData(90, 1.0, false, false)]
    [InlineData(180.2, 1.0, false, true)]
    [InlineData(37, 1.5, false, true)]
    [InlineData(-120, 0.7, false, false)]
    [InlineData(5, 1.0, true, true)]
    public void AFramesSkyIsWhatEveryPhotositeOfItSays(double degrees, float scale, bool mirrored, bool shifted)
    {
        var plane = Sky(new Random(29));
        plane[31, 57] = float.NaN;
        var toCanvas = Matrix3x2.CreateTranslation(-Width / 2f, -Height / 2f) * Matrix3x2.CreateScale(mirrored ? -scale : scale, scale)
            * Matrix3x2.CreateRotation((float)(degrees * Math.PI / 180)) * Matrix3x2.CreateTranslation(131.3f, 118.6f);
        var shifts = shifted ? new ChannelShifts(new(0.8f, -0.4f), default, new(-1.3f, 0.6f), new(0.002f, 0f, -0.003f), new(Width / 2f, Height / 2f)) : ChannelShifts.None;
        const int canvasWidth = 263, canvasHeight = 238;

        var read = LocalSky.Read(new Image([plane], BitDepth.Float32, 65535f, 0f, 0f, default), CfaLevel.Unchanged, Pattern, LightPatches.InOnePiece(plane.GetLength(1), plane.GetLength(0), toCanvas), shifts, canvasWidth, canvasHeight);

        var (blocks, worst) = (0, 0.0);
        var deltas = ChannelDeltas.For(shifts, toCanvas);
        for (var block = 0; block < read.Grid.Blocks; block++)
        {
            var (left, top) = ((block % read.Grid.Columns * read.Grid.ColumnWidth) - 0.5f, (block / read.Grid.Columns * read.Grid.RowHeight) - 0.5f);
            for (var place = 0; place < 4; place++)
            {
                var (values, weights, at) = (new List<float>(), new List<float>(), new List<Vector2>());
                var (weight, middle) = (0f, Vector2.Zero);
                for (var y = place >> 1; y < Height; y += 2)
                {
                    for (var x = place & 1; x < Width; x += 2)
                    {
                        var p = deltas.Place(Pattern[place >> 1, place & 1], Vector2.Transform(new Vector2(x, y), toCanvas));
                        var across = MathF.Min(p.X + scale, left + read.Grid.ColumnWidth) - MathF.Max(p.X - scale, left);
                        var down = MathF.Min(p.Y + scale, top + read.Grid.RowHeight) - MathF.Max(p.Y - scale, top);
                        if (float.IsFinite(plane[y, x]) && across > 0f && down > 0f)
                        {
                            var its = across * down / (4f * scale * scale);
                            (weight, middle) = (weight + its, middle + (its * (p - new Vector2(left, top))));
                            values.Add(plane[y, x]);
                            weights.Add(its);
                            at.Add(p);
                        }
                    }
                }
                var name = $"block {block}, place {place}: {values.Count} photosites that count {weight}";
                var enough = read.Grid.ColumnWidth * read.Grid.RowHeight / (scale * scale) / 16f;
                float.IsNaN(read.Values[place][block]).ShouldBe(weight < enough, name);
                if (weight < enough)
                {
                    continue;
                }
                middle = (middle / weight) + new Vector2(left, top);
                var (sky, spread) = RobustPlaneTests.PlainFit(middle, [.. values], [.. weights], [.. at]);
                blocks++;
                worst = Math.Max(worst, Math.Abs(read.Values[place][block] - sky) / (spread / Math.Sqrt(values.Count)));
                read.Spread[place][block].ShouldBe(spread, 0.03f * spread, name);
                read.AtX[place][block].ShouldBe(middle.X, 0.01f, name);
                read.AtY[place][block].ShouldBe(middle.Y, 0.01f, name);
            }
        }
        output.WriteLine($"{blocks} skies of {4 * read.Grid.Blocks}, {worst:E1} of their own noise apart at most");
        blocks.ShouldBeGreaterThan(60);
        worst.ShouldBeLessThan(0.05);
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
        => LocalSky.Read(new Image([plane], BitDepth.Float32, 65535f, 0f, 0f, default), CfaLevel.Unchanged, Pattern, LightPatches.InOnePiece(plane.GetLength(1), plane.GetLength(0), Matrix3x2.Identity), ChannelShifts.None, Width, Height);
}
