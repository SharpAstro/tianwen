using System;
using Shouldly;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>The star search looks at plain sky many pixels at a time (<see cref="Image.NextOverTheSky"/>), and passes over no pixel that would start a star or has no value.</summary>
public class NextOverTheSkyTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(64)]
    [InlineData(1001)]
    public void NoPixelIsPassedOverThatIsAsked(int width)
    {
        var random = new Random(31);
        for (var round = 0; round < 40; round++)
        {
            var (row, sky, least) = (new float[width], new float[width], new float[width]);
            for (var x = 0; x < width; x++)
            {
                sky[x] = random.Next(300) == 0 ? float.NaN : 100f + (x * 0.01f);
                least[x] = random.Next(300) == 0 ? float.NaN : 5f;
                row[x] = random.Next(round < 20 ? 25 : 400) switch
                {
                    0 => float.NaN,
                    1 => sky[x] + 80f,
                    2 => sky[x] + least[x], // as much as it has to stand over the sky, and no more
                    3 => float.PositiveInfinity,
                    _ => sky[x] + (4f * (random.NextSingle() - 0.5f)),
                };
            }

            var asked = new bool[width];
            for (var x = 0; (x = Image.NextOverTheSky(row, sky, least, x)) < width; x++)
            {
                asked[x] = true;
            }

            for (var x = 0; x < width; x++)
            {
                if (float.IsNaN(row[x]) || row[x] - sky[x] > least[x])
                {
                    asked[x].ShouldBeTrue($"round {round}, pixel {x} of {width}: {row[x]} over {sky[x]}, by more than {least[x]}");
                }
            }
        }
    }

    [Fact]
    public void PlainSkyIsPassedOver()
    {
        var (row, sky, least) = (new float[800], new float[800], new float[800]);
        least.AsSpan().Fill(1f);
        row[555] = 2f;

        Image.NextOverTheSky(row, sky, least, 0).ShouldBe(System.Numerics.Vector.IsHardwareAccelerated ? 555 : 0);
        Image.NextOverTheSky(row, sky, least, 556).ShouldBeGreaterThan(System.Numerics.Vector.IsHardwareAccelerated ? 780 : 555);
    }
}
