using System;
using Shouldly;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// R15's context rule (<see cref="ContextWindow"/>), the one the exporter and the runner share: the window's grid is the
/// frame's, floored toward minus infinity; a context pixel is the float32 mean of its block's pixels, each clamped into the
/// frame, in order; the tile of R15's numbers sits in context pixels 96 to 159; and the block grid made once gives every tile
/// the values the rule gives it alone.
/// </summary>
public class ContextWindowTests
{
    [Theory]
    [InlineData(384, 0)]
    [InlineData(388, 1)]
    [InlineData(383, -1)]
    [InlineData(0, -96)]
    [InlineData(1, -96)]
    [InlineData(3, -96)]
    [InlineData(4, -95)]
    [InlineData(-1, -97)]
    [InlineData(-4, -97)]
    [InlineData(-5, -98)]
    public void TheWindowsFirstBlockIsFlooredTowardMinusInfinity(int origin, int expected)
        // floor((origin + 128 - 512) / 4): at 383 that is floor(-0.25) = -1, where C#'s division would give 0.
        => ContextWindow.FirstBlock(origin, tile: 256, contextPx: 1024, down: 4).ShouldBe(expected);

    [Theory]
    [InlineData(512, 640)]
    [InlineData(0, 0)]
    [InlineData(1344, 1100)]
    public void ATileOnTheFourPixelGridSitsInContextPixels96To159(int x0, int y0)
    {
        // A frame of zeros with the tile's own pixels at 1: the context is 1 exactly where the tile is, and 0 elsewhere where no
        // part of the tile is a frame's edge the window reaches past (a clamped pixel there is the tile's).
        const int width = 1600, height = 1356, tile = 256;
        var frame = new float[width * height];
        for (var y = y0; y < y0 + tile; y++)
        {
            frame.AsSpan((y * width) + x0, tile).Fill(1f);
        }
        var context = new float[256 * 256];

        ContextWindow.Cut(new ContextSource(frame, width, height), x0, y0, tile, 1024, 4, context);

        for (var i = 0; i < 256; i++)
        {
            for (var j = 0; j < 256; j++)
            {
                var inTile = i is >= 96 and <= 159 && j is >= 96 and <= 159;
                if (inTile)
                {
                    context[(i * 256) + j].ShouldBe(1f, $"context ({i}, {j})");
                }
                else if (x0 > 0 && y0 > 0 && x0 + tile < width && y0 + tile < height)
                {
                    context[(i * 256) + j].ShouldBe(0f, $"context ({i}, {j})");
                }
            }
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-5, -7)]
    [InlineData(3, 2)]
    [InlineData(33, 21)]
    [InlineData(38, 26)]
    [InlineData(-30, 40)]
    public void AContextPixelIsTheFloat32MeanOfItsBlocksClampedPixelsInOrder(int x0, int y0)
    {
        // A small frame and a window far past it on some sides: every value is the rule's, to the bit, against a reference
        // written out longhand (floor, clamp, the rows of a block in order, then / 16).
        const int width = 40, height = 30, tile = 8, contextPx = 32, down = 4, side = contextPx / down;
        var frame = RandomFrame(width, height, seed: x0 * 31 + y0);
        var context = new float[side * side];

        ContextWindow.Cut(new ContextSource(frame, width, height), x0, y0, tile, contextPx, down, context);

        var by0 = (int)Math.Floor((y0 + (tile / 2.0) - (contextPx / 2.0)) / down);
        var bx0 = (int)Math.Floor((x0 + (tile / 2.0) - (contextPx / 2.0)) / down);
        for (var i = 0; i < side; i++)
        {
            for (var j = 0; j < side; j++)
            {
                var sum = 0f;
                for (var a = 0; a < down; a++)
                {
                    for (var b = 0; b < down; b++)
                    {
                        var y = Math.Clamp((down * (by0 + i)) + a, 0, height - 1);
                        var x = Math.Clamp((down * (bx0 + j)) + b, 0, width - 1);
                        sum += frame[(y * width) + x];
                    }
                }
                BitConverter.SingleToInt32Bits(context[(i * side) + j]).ShouldBe(BitConverter.SingleToInt32Bits(sum / 16f), $"context ({i}, {j})");
            }
        }
    }

    [Fact]
    public void BeyondTheFrameAPixelTakesTheNearestOnes()
    {
        // A window wholly past the frame's top-left corner reads the corner pixel alone.
        const int width = 20, height = 20;
        var frame = RandomFrame(width, height, seed: 3);
        var context = new float[16 * 16];

        ContextWindow.Cut(new ContextSource(frame, width, height), -200, -200, 8, 64, 4, context);

        foreach (var v in context)
        {
            v.ShouldBe(frame[0], 1e-6f);
        }
    }

    [Fact]
    public void ANaNCountsAsZeroAsAStoredTileHoldsIt()
    {
        var frame = new float[16 * 16];
        frame.AsSpan().Fill(1f);
        frame[0] = float.NaN;
        var context = new float[4 * 4];

        ContextWindow.Cut(new ContextSource(frame, 16, 16), 4, 4, 8, 16, 4, context);

        context[0].ShouldBe(15f / 16f);
        context[1].ShouldBe(1f);
    }

    [Fact]
    public void ARectangleOfTheFrameGivesWhatTheWholeFrameGives()
    {
        // The exporter's draw: a square that reaches past the frame on two sides, holding every pixel the context reads.
        const int width = 300, height = 260, tile = 64, contextPx = 256, down = 4, side = 64;
        var frame = RandomFrame(width, height, seed: 11);
        var (rx, ry, size) = (-120, 40, 400);
        var region = new float[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var fy = Math.Clamp(ry + y, 0, height - 1);
                var fx = Math.Clamp(rx + x, 0, width - 1);
                region[(y * size) + x] = (rx + x < 0 || ry + y >= height) ? float.NaN : frame[(fy * width) + fx];
            }
        }
        var whole = new float[side * side];
        var part = new float[side * side];

        ContextWindow.Cut(new ContextSource(frame, width, height), 10, 150, tile, contextPx, down, whole);
        ContextWindow.Cut(new ContextSource(region, rx, ry, size, size, width, height), 10, 150, tile, contextPx, down, part);

        part.ShouldBe(whole);
    }

    [Fact]
    public void ASourceThatDoesNotHoldWhatTheContextReadsIsRefused()
    {
        var region = new float[64 * 64];

        Should.Throw<ArgumentException>(() => ContextWindow.Cut(new ContextSource(region, 100, 100, 64, 64, 1000, 1000), 100, 100, 64, 256, 4, new float[64 * 64]))
            .Message.ShouldContain("the source holds rows 100 to 163");
    }

    [Theory]
    [InlineData(256, 1024, 4, null)]
    [InlineData(256, 256, 1, null)]
    [InlineData(256, 1024, 0, "at least 1")]
    [InlineData(256, 128, 1, "holds the tile")]
    [InlineData(256, 1026, 4, "whole number")]
    [InlineData(255, 1024, 4, "even tile")]
    public void AWindowThatMakesNoContextSaysWhy(int tile, int contextPx, int down, string? why)
    {
        var refusal = ContextWindow.Refusal(tile, contextPx, down);

        if (why is null)
        {
            refusal.ShouldBeNull();
        }
        else
        {
            refusal.ShouldNotBeNull().ShouldContain(why);
        }
    }

    [Fact]
    public void TheFramesBlockGridGivesEveryTileTheContextTheRuleGivesIt()
    {
        // Once per frame (the runner) or once per tile (the exporter): the same values to the bit, at every place a pass of
        // windows takes, from past the top-left corner to past the bottom-right one.
        const int width = 523, height = 411, tile = 256, contextPx = 1024, down = 4, side = 256;
        var frame = RandomFrame(width, height, seed: 5);
        var source = new ContextSource(frame, width, height);
        var blocks = ContextBlocks.ForTiles(source, tile, contextPx, down, minX: -128, maxX: width - 128, minY: -128, maxY: height - 127);
        var fromBlocks = new float[side * side];
        var fromRule = new float[side * side];

        foreach (var (x0, y0) in new[] { (-128, -128), (-16, 96), (0, 0), (101, 37), (width - 128, height - 127), (267, 155) })
        {
            blocks.Cut(x0, y0, tile, contextPx, fromBlocks);
            ContextWindow.Cut(source, x0, y0, tile, contextPx, down, fromRule);

            fromBlocks.AsSpan().SequenceEqual(fromRule).ShouldBeTrue($"tile at ({x0}, {y0})");
        }
        Should.Throw<ArgumentException>(() => blocks.Cut(width, height + 64, tile, contextPx, fromBlocks));
    }

    private static float[] RandomFrame(int width, int height, int seed)
    {
        var rng = new Random(seed);
        var frame = new float[width * height];
        for (var i = 0; i < frame.Length; i++)
        {
            frame[i] = (float)rng.NextDouble();
        }
        return frame;
    }
}
