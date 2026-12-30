using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Shouldly;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="MosaicMedians"/> counts where <see cref="StatisticsHelper.MedianFast(Span{float})"/> sorts, and says the same of every colour's samples, to the bit.
/// </summary>
public class MosaicMediansTests
{
    public static TheoryData<string, int, int> Frames => new()
    {
        { "sky", 640, 480 }, { "sky", 203, 157 }, { "sky", 6, 4 }, { "sky", 7, 5 }, { "sky", 2, 2 }, { "sky", 9, 1 }, { "sky", 1, 9 }, { "sky", 1, 1 },
        { "stars and gaps", 640, 480 }, { "infinities", 203, 157 }, { "around zero", 203, 157 }, { "tiny", 203, 157 },
        { "one value", 203, 157 }, { "two values", 640, 480 }, { "far apart", 640, 480 }, { "gaps alone", 203, 157 },
        // The middle of a colour is infinite: its bin reaches into the NaNs.
        { "mostly plus infinity", 203, 157 }, { "mostly minus infinity", 203, 157 }, { "half plus infinity", 640, 480 }, { "half minus infinity", 640, 480 },
        { "both infinities", 640, 480 },
    };

    [Theory]
    [MemberData(nameof(Frames))]
    public void TheMediansAreThoseOfTheSortedColours(string what, int width, int height)
    {
        var random = new Random(11);
        var mosaic = new float[width * height];
        for (var i = 0; i < mosaic.Length; i++)
        {
            mosaic[i] = Sample(what, i, random);
        }

        foreach (int[] colourOf in new int[][] { [0, 1, 1, 2], [2, 1, 1, 0], [1, 0, 2, 1], [1, 2, 0, 1] })
        {
            // What was in the working memory before must not matter.
            var work = new int[MosaicMedians.Workspace];
            work.AsSpan().Fill(-1);
            var medians = new float[3];
            MosaicMedians.Of(mosaic, width, colourOf, work, medians);

            float[] expected = [Sorted(mosaic, width, colourOf, 0), Sorted(mosaic, width, colourOf, 1), Sorted(mosaic, width, colourOf, 2)];
            MemoryMarshal.AsBytes<float>(medians).SequenceEqual(MemoryMarshal.AsBytes<float>(expected))
                .ShouldBeTrue($"{what}, {width} x {height}: {string.Join(", ", medians)}, sorted {string.Join(", ", expected)}");
        }
    }

    private static float Sample(string what, int i, Random random)
    {
        var sky = 1000f + (60f * (random.NextSingle() + random.NextSingle() + random.NextSingle() - 1.5f));
        return what switch
        {
            "stars and gaps" => random.Next(50) switch { 0 => float.NaN, 1 => 2000f + random.Next(60_000), _ => sky },
            "infinities" => random.Next(5) switch { 0 => float.PositiveInfinity, 1 => float.NegativeInfinity, 2 => -sky, _ => sky },
            "around zero" => sky - 1000f,
            "tiny" => (sky - 1000f) * 1e-40f,
            "one value" => 512f,
            "two values" => random.Next(2) == 0 ? 100f : 900f,
            // Exactly half and half of each colour, so the two in the middle are not in one bin.
            "far apart" => i / 2 % 2 == 0 ? -100f + (i % 7) : 900f + (i % 7),
            "gaps alone" => float.NaN,
            "mostly plus infinity" => random.Next(3) == 0 ? sky : float.PositiveInfinity,
            "mostly minus infinity" => random.Next(3) == 0 ? sky : float.NegativeInfinity,
            "half plus infinity" => i / 2 % 2 == 0 ? sky : float.PositiveInfinity,
            "half minus infinity" => i / 2 % 2 == 0 ? float.NegativeInfinity : sky,
            "both infinities" => i / 2 % 2 == 0 ? float.NegativeInfinity : float.PositiveInfinity,
            _ => sky,
        };
    }

    private static float Sorted(float[] mosaic, int width, int[] colourOf, int colour)
    {
        var samples = new List<float>();
        for (var i = 0; i < mosaic.Length; i++)
        {
            if (colourOf[(i / width % 2 * 2) + (i % width % 2)] == colour && !float.IsNaN(mosaic[i]))
            {
                samples.Add(mosaic[i]);
            }
        }
        return StatisticsHelper.MedianFast(CollectionsMarshal.AsSpan(samples));
    }
}
