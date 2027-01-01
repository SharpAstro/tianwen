using System;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;

namespace TianWen.Lib.Imaging;

public partial class Image
{
    /// <summary>
    /// This picture, a stretched one, with its dark structures made darker: dust before a nebula, dark clouds before a field of stars. Sky beside something bright is no dark structure and stays as it is
    /// (<see cref="DustLanes"/>).
    /// </summary>
    /// <remarks>
    /// Every colour of a pixel is multiplied by the same factor, so its hue stays and its noise shrinks with its light. A pixel that is brighter than what lies round the structure, a star in front of it, loses
    /// only what the dark behind it loses. Where there is no dark structure the picture stays as it is to the last bit.
    /// </remarks>
    /// <param name="amount">How much deeper: at 1 a lane comes out about twice as deep, one at 70 % of the light beside it at about half of it. 0 and up.</param>
    /// <param name="widest">The widest structure that is made darker, px, of which one a quarter as wide or less counts in full; null for a sixth of the picture's shorter side. One past
    /// <see cref="DustLanes.MostWidthOf"/> counts as that.</param>
    /// <param name="done">How much of the picture became darker, and by how much at most.</param>
    public Image DarkenDust(float amount, int? widest, out DarkenedDust done)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(amount);
        var (columns, rows) = DustLanes.GridOf(Width, Height);
        using var cellBlock = ScratchMemory.Rent<float>(2 * columns * rows);
        var absent = AbsentPixels();
        DustLanes.Find(Width, Height, absent, LightOfRows, widest ?? DustLanes.WidestOf(Width, Height), cellBlock.AsMemory());
        var dust = new DustMap(cellBlock.AsMemory(), columns, rows);

        // Counted row by row over the pixels: the spline draws a narrow structure shallower than its cells say.
        var (held, lost, least) = (new int[Height], new int[Height], new float[Height]);
        var darker = CreateChannelData(ChannelCount, Height, Width);
        ParallelFor.RunBands(Height, (from, to) =>
        {
            using var factorBlock = ScratchMemory.Rent<float>(Width);
            using var rowBlock = ScratchMemory.Rent<float>(dust.ScratchLength);
            var factors = factorBlock.AsSpan();
            for (var y = from; y < to; y++)
            {
                // The pixels' own brightness first, in the place of what they keep of it.
                LightOfRows(y, 1, factors);
                var row = dust.Row(y, amount, rowBlock.AsSpan());
                for (var x = 0; x < factors.Length; x++)
                {
                    factors[x] = row.Of(x, factors[x]);
                }

                (held[y], lost[y], least[y]) = CountDarkened(y, factors, absent);
                for (var c = 0; c < ChannelCount; c++)
                {
                    TensorPrimitives.Multiply(GetChannelSpan(c).Slice(y * Width, Width), factors, MemoryMarshal.CreateSpan(ref darker[c][y, 0], Width));
                }
            }
        });

        var (picture, darkened, deepest) = (0L, 0L, 1f);
        for (var y = 0; y < Height; y++)
        {
            picture += held[y];
            darkened += lost[y];
            deepest = MathF.Min(deepest, least[y]);
        }

        done = new DarkenedDust(picture == 0 ? 0 : darkened / (float)picture, deepest);
        return new Image(darker, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta);
    }

    // How bright the pixels of some rows are, each the mean of its colours.
    private void LightOfRows(int from, int rows, Span<float> light)
    {
        var (start, count) = (from * Width, rows * Width);
        var red = GetChannelSpan(0).Slice(start, count);
        if (ChannelCount < 3)
        {
            red.CopyTo(light);
            return;
        }

        var green = GetChannelSpan(1).Slice(start, count);
        var blue = GetChannelSpan(2).Slice(start, count);
        for (var i = 0; i < count; i++)
        {
            light[i] = (red[i] + green[i] + blue[i]) / 3;
        }
    }

    // The pixels of a row that hold a picture, those of them that lose more than a twentieth of their light, and the least that one of them keeps. A pixel without light has none to lose.
    private (int Held, int Lost, float Least) CountDarkened(int y, ReadOnlySpan<float> factors, BitMatrix? absent)
    {
        var isColour = ChannelCount >= 3;
        var red = GetChannelSpan(0).Slice(y * Width, Width);
        var green = isColour ? GetChannelSpan(1).Slice(y * Width, Width) : default;
        var blue = isColour ? GetChannelSpan(2).Slice(y * Width, Width) : default;
        var (held, lost, least) = (0, 0, 1f);
        for (var x = 0; x < Width; x++)
        {
            var light = isColour ? red[x] + green[x] + blue[x] : red[x];
            if (!float.IsFinite(light) || (absent is { } ring && ring[y, x]))
            {
                continue;
            }

            held++;
            if (light > 0)
            {
                lost += factors[x] < 0.95f ? 1 : 0;
                least = MathF.Min(least, factors[x]);
            }
        }

        return (held, lost, least);
    }
}
