using System;
using System.Collections.Generic;
using System.Linq;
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
                read.Spread[place][block].ShouldBe(spread, 0.06f * spread, name);
                read.AtX[place][block].ShouldBe(middle.X, 0.01f, name);
                read.AtY[place][block].ShouldBe(middle.Y, 0.01f, name);
            }
        }
        output.WriteLine($"{blocks} skies of {4 * read.Grid.Blocks}, {worst:E1} of their own noise apart at most");
        blocks.ShouldBeGreaterThan(60);
        worst.ShouldBeLessThan(0.1);
    }

    /// <summary>
    /// A block is read for both greens, or for neither, whichever of them is the one that says nothing: too steep (<see cref="LocalSky.SteepBlocks"/>), or hardly there. One level is given back for green, so with one of them
    /// read and the other held from beside its cells stood at two, a grid of dots: the block here stands 300 over those beside it.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public void BothGreensOfABlockAreReadOrNeither(int place, bool isMissing)
    {
        const int column = 2, row = 2;
        var random = new Random(31);
        var plane = Sky(random);
        var grid = Read(plane).Grid;
        var (left, top) = ((int)(column * grid.ColumnWidth), (int)(row * grid.RowHeight));
        for (var y = top; y < top + (int)grid.RowHeight; y++)
        {
            for (var x = left; x < left + (int)grid.ColumnWidth; x++)
            {
                plane[y, x] += 300f;
                if ((((y & 1) << 1) | (x & 1)) == place)
                {
                    plane[y, x] = isMissing ? float.NaN : plane[y, x] + (600f * (random.NextSingle() - 0.5f));
                }
            }
        }

        var readings = Read(plane);
        var middle = new Vector2(((column + 0.5f) * grid.ColumnWidth) - 0.5f, ((row + 0.5f) * grid.RowHeight) - 0.5f);
        var block = (row * grid.Columns) + column;
        var alone = Math.Abs(readings.Values[3 - place][block] - 1000f - (0.3f * middle.X));
        var sky = LocalSky.Of(readings, new LocalSky.SteepBlocks());

        output.WriteLine($"the other green of the block reads {alone:0} over the sky; levelled the two stand {sky.At(1, middle) - sky.At(2, middle):0.0} apart, green {sky.At(1, middle) - 1000f - (0.3f * middle.X):0} over it");
        alone.ShouldBe(300f, 10f, "premise");
        Math.Abs(sky.At(1, middle) - sky.At(2, middle)).ShouldBeLessThan(10f);
        Math.Abs(sky.At(1, middle) - 1000f - (0.3f * middle.X)).ShouldBeLessThan(10f);
    }

    /// <summary>
    /// The burnt-out top of something steep is as calm as the sky, and it is not read as one: the steep blocks round it, which are left out, would take it over, and in the dark place beside the core of the Orion Nebula the sky
    /// taken off rose by most of white from one block to the next. What is calm inside a bright ring is read, and so is the bright side of an edge that crosses the picture.
    /// </summary>
    [Theory]
    [InlineData(Steep.Top, false)]
    [InlineData(Steep.Ring, true)]
    [InlineData(Steep.Edge, true)]
    public void TheTopOfSomethingSteepIsNoSky(Steep what, bool isRead)
    {
        const int column = 2, row = 2;
        var plane = Sky(new Random(37));
        var grid = Read(plane).Grid;
        var middle = MiddleOf(grid, column, row);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var far = Vector2.Distance(new Vector2(x, y), middle);
                plane[y, x] = what switch
                {
                    // Burnt out over the whole block, and back at the sky's level within the next one.
                    Steep.Top => far < 25f ? 60_000f : plane[y, x] + (59_000f * MathF.Exp((25f - far) / 3f)),
                    // 300 over the sky inside, and 3000 on the ring, which goes through the blocks round it.
                    Steep.Ring => plane[y, x] + (far < 25f ? 300f : 3000f * MathF.Exp(-(far - 33f) * (far - 33f) / 36f)),
                    // Forty times as bright from the fourth column on, and back at the sky's level within the third.
                    _ => plane[y, x] + (40_000f * MathF.Exp(MathF.Min(0f, (x - (3f * grid.ColumnWidth) + 0.5f) / 3f))),
                };
            }
        }

        var (readings, steep) = (Read(plane), new LocalSky.SteepBlocks());
        // By the block to its right where there is an edge, which is of that bright side.
        var block = (row * grid.Columns) + column + (what is Steep.Edge ? 1 : 0);
        var at = MiddleOf(grid, block % grid.Columns, row);
        var own = readings.Values[0][block];
        var sky = LocalSky.Of(readings, steep);
        var later = LocalSky.Of(Read(plane), steep);

        output.WriteLine($"{what}: the block reads {own:0}, the sky there is taken to be {sky.At(0, at):0}");
        own.ShouldBe(1000f + (0.3f * at.X) + what switch { Steep.Top => 59_000f, Steep.Ring => 300f, _ => 40_000f }, 60f, "premise");
        for (var place = 0; place < 4; place++)
        {
            sky.At(place, at).ShouldBe(isRead ? own : 1000f + (0.3f * at.X), 100f);
            later.At(place, at).ShouldBe(sky.At(place, at), "the frames after it leave out the same blocks");
        }
        if (what is Steep.Top)
        {
            // And none of the blocks beside it has taken it over.
            for (var i = 0; i < grid.Blocks; i++)
            {
                var beside = MiddleOf(grid, i % grid.Columns, i / grid.Columns);
                sky.At(0, beside).ShouldBe(1000f + (0.3f * beside.X), 150f, $"block {i}");
            }
        }
    }

    /// <summary>Both greens are left out where one of them is steep, so a top is enclosed for both as soon as the blocks of either close the ring round it.</summary>
    [Fact]
    public void TheSteepBlocksOfBothGreensEncloseATop()
    {
        // Three by three blocks with a top of 100 in the middle. Of one green the block beneath it is calm, of the other the one above, and blue has a steep block at two sides only.
        float[] Blocks() => [1f, 2f, 1f, 2f, 100f, 2f, 1f, 2f, 1f];
        float[] Spread(params int[] steep) => [.. Enumerable.Range(0, 9).Select(i => steep.Contains(i) ? 9f : 1f)];
        float[][] read = [Blocks(), Blocks(), Blocks(), Blocks()];

        new LocalSky.SteepBlocks().LeaveOut(read, [Spread(1, 3, 5, 7), Spread(1, 3, 5), Spread(3, 5, 7), Spread(3, 5)], colours: [0, 1, 1, 2], new BlockGrid(96, 96, 3, 3));

        read.Select(static blocks => blocks[4]).ShouldBe([float.NaN, float.NaN, float.NaN, 100f]);
    }

    /// <summary>What lies over the blocks that enclose it by less than those spread is no top: they are as high themselves in places.</summary>
    [Fact]
    public void WhatHardlyStandsOverTheSteepBlocksRoundItIsRead()
    {
        float[] blocks = [1f, 2f, 1f, 2f, 8f, 2f, 1f, 2f, 1f];
        new LocalSky.SteepBlocks().LeaveOut([blocks], [[1f, 9f, 1f, 9f, 1f, 9f, 1f, 9f, 1f]], colours: [0], new BlockGrid(96, 96, 3, 3));
        blocks.ShouldBe([1f, float.NaN, 1f, float.NaN, 8f, float.NaN, 1f, float.NaN, 1f]);
    }

    /// <summary>A block that stands high beside one that an earlier frame read as sky, and took off, is no top, whatever this frame has on its other side.</summary>
    [Fact]
    public void WhatHangsTogetherWithSkyThatAnEarlierFrameReadIsRead()
    {
        const float none = float.NaN;
        var steep = new LocalSky.SteepBlocks();
        var grid = new BlockGrid(9 * LocalSky.BlockPx, LocalSky.BlockPx, 9, 1);

        Read([2f, none, none, none, none, none, none, none, none], [1f, none, none, none, none, none, none, none, none]).ShouldBe([2f, none, none, none, none, none, none, none, none]);
        Read([2f, 100f, 3f, 3f, 3f, 1f, 1f, 1f, 1f], [1f, 1f, 9f, 9f, 9f, 1f, 1f, 1f, 1f]).ShouldBe([2f, 100f, none, none, none, 1f, 1f, 1f, 1f]);

        float[] Read(float[] blocks, float[] spread)
        {
            steep.LeaveOut([blocks], [spread], colours: [0], grid);
            return blocks;
        }
    }

    public enum Steep
    {
        Top,
        Ring,
        Edge,
    }

    private static Vector2 MiddleOf(BlockGrid grid, int column, int row) => new(((column + 0.5f) * grid.ColumnWidth) - 0.5f, ((row + 0.5f) * grid.RowHeight) - 0.5f);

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
