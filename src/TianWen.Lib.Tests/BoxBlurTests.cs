using System;
using Shouldly;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>A box blur of four rows, and of all columns, side by side gives every value that running one window after another does (<see cref="BoxBlur"/>).</summary>
public class BoxBlurTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 9)]
    [InlineData(3, 4)]
    [InlineData(7, 8)]
    [InlineData(8, 7)]
    [InlineData(33, 21)]
    [InlineData(64, 30)]
    public void EveryValueIsThePlainLoopsToTheBit(int width, int height)
    {
        var random = new Random((width * 100) + height);
        foreach (var radius in new[] { 0, 1, 2, 3, 10, 70 })
        {
            foreach (var withHoles in new[] { false, true })
            {
                var values = new float[width * height];
                foreach (ref var value in values.AsSpan())
                {
                    value = withHoles && random.Next(90) == 0 ? float.NaN : (random.NextSingle() - 0.3f) * MathF.Exp(random.NextSingle() * 9f);
                }
                float[] expected = [.. values];
                PlainBlur(expected, width, height, radius);

                float[] picture = [.. values];
                var handed = 0;
                BoxBlur.Thrice(picture, width, height, radius, (y, row) =>
                {
                    y.ShouldBe(handed++, "row after row");
                    for (var x = 0; x < width; x++)
                    {
                        row[x].ShouldBe(expected[(y * width) + x], $"({x}, {y}) of {width} x {height}, radius {radius}, handed out");
                    }
                });
                handed.ShouldBe(height);
                picture.ShouldBe(values, "a picture whose blurred rows are handed out stays as it is");

                BoxBlur.Thrice(values, width, height, radius);

                for (var i = 0; i < values.Length; i++)
                {
                    values[i].ShouldBe(expected[i], $"({i % width}, {i / width}) of {width} x {height}, radius {radius}");
                }
            }
        }
    }

    private static void PlainBlur(float[] data, int width, int height, int radius)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            var rows = new float[data.Length];
            for (var y = 0; y < height; y++)
            {
                PlainWindow(data, rows, y * width, 1, width, radius, static (sum, count) => (float)(sum / count));
            }
            for (var x = 0; x < width; x++)
            {
                PlainWindow(rows, data, x, width, height, radius, static (sum, count) => (float)(sum * (1.0 / count)));
            }
        }
    }

    // One window's way along a row or down a column.
    private static void PlainWindow(float[] src, float[] dst, int first, int step, int length, int radius, Func<double, int, float> mean)
    {
        var (sum, count) = (0.0, 0);
        for (var i = 0; i <= Math.Min(radius, length - 1); i++)
        {
            sum += src[first + (i * step)];
            count++;
        }
        for (var i = 0; i < length; i++)
        {
            dst[first + (i * step)] = mean(sum, count);
            if (i + radius + 1 < length)
            {
                sum += src[first + ((i + radius + 1) * step)];
                count++;
            }
            if (i - radius >= 0)
            {
                sum -= src[first + ((i - radius) * step)];
                count--;
            }
        }
    }
}
