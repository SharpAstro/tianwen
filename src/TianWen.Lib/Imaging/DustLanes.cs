using System;
using System.Collections.Immutable;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging;

/// <summary>What <see cref="Image.DarkenDust"/> did to a picture.</summary>
/// <param name="Share">The share of its pixels that lost more than a twentieth of their light.</param>
/// <param name="Least">The least that a pixel of it kept of its light, 0 to 1.</param>
public readonly record struct DarkenedDust(float Share, float Least);

/// <summary>The dark structures of a stretched picture: for each place how much darker it is than the light round it, and how bright that light is. What is found is a <see cref="DustMap"/>.</summary>
/// <remarks>
/// <para><b>What counts as dark.</b> The usual filters hold a picture against a blurred copy of itself. Beside a bright nebula the blurred copy is bright too, so plain sky there counts as dark, and the nebula gets a
/// black rim. Here the picture is filled up from all sides instead (<see cref="GreyMorphology.Close"/>): a lane with light on both sides fills up to that light, and sky beside a nebula has light on one side only
/// and stays as it is. The depth of a place is its own light over the light it is filled up to.</para>
/// <para><b>Sizes.</b> The filling is done with five discs, from the widest asked for down to a quarter of it, and the depth is the mean over them. Dust up to a quarter of the widest counts in all of them and so
/// in full; wider dust counts the less the wider it is. Where a disc ends within a dark place, a fifth of its depth ends there, and no edge is seen.</para>
/// <para><b>Stars</b> are bright things with sky between them. They are taken out first: each cell is the median of its pixels, and what is brighter and narrower than some 28 pixels is cut down
/// (<see cref="GreyMorphology.Open"/>). That alone leaves the whole picture in plates as wide as the disc, so their steps are evened out, and nothing more: a cell beside a dark edge keeps its light. Where a
/// cell is darker than all that, a globule or a thread of a lane, it is read as it is. A star wider than 28 pixels stays, and the gap between two such is a lane like any other; a picture without its stars
/// has no such gaps.</para>
/// <para><b>What lies round a place</b> is read off a smoothed copy, for grain is filled up as well as dust. Beside a sharp bright edge the smoothed copy is brighter than the sky there, so what lies
/// round a place is never more than the picture itself is filled up to.</para>
/// <para><b>Plain sky</b> is left alone twice over. What is filled up by chance is told from the sky itself, by how much cells of the darker half differ that lie a few cells apart, mottles of the
/// sky included. And a place counts only as far as the light round it stands above the sky, or the place below it.</para>
/// </remarks>
internal static class DustLanes
{
    /// <summary>The side of the square cells that the structures are looked for in, px.</summary>
    internal const int Cell = 4;

    /// <summary>The least width of a structure that can be asked for, px: the smallest disc's.</summary>
    internal const int LeastWidth = 2 * LeastRadius * Cell;

    private const int LeastRadius = 2;

    private const int Sizes = 5;

    private const int StarRadius = 2;

    // How far apart two cells lie that a mottle of the sky does not make alike.
    private const int Apart = 4;

    private const float Noises = 2.5f;

    // The darkest that a place counts as, of the light round it.
    private const float LeastShare = 0.25f;

    // The darkest that a cell counts as: the darkest grey of an 8-bit screen. Below it a ratio says nothing, and a sky that was clipped to black is as dark as what lies round it.
    private const float Black = 1f / 255;

    /// <summary>The widest structure worked on where none is asked for: a sixth of the picture's shorter side.</summary>
    internal static int WidestOf(int width, int height) => Math.Max(LeastWidth, Math.Min(width, height) / 6);

    /// <summary>The widest structure that says anything for a picture: four times its longer side, at which all of it counts in full. A wider one would only ask for room past the picture.</summary>
    internal static int MostWidthOf(int width, int height) => Math.Max(LeastWidth, 4 * Math.Max(width, height));

    /// <summary>The cells of a picture, those at its right and lower edge with fewer pixels.</summary>
    internal static (int Width, int Height) GridOf(int width, int height) => ((width + Cell - 1) / Cell, (height + Cell - 1) / Cell);

    /// <summary>Writes how bright the pixels of some rows of a stretched picture are, each the mean of its colours, row after row. Asked by several threads at once.</summary>
    /// <param name="from">The first row.</param>
    /// <param name="rows">How many rows.</param>
    /// <param name="light">Takes them.</param>
    internal delegate void LightOfRows(int from, int rows, Span<float> light);

    /// <summary>
    /// Finds the dark structures of a stretched picture.
    /// </summary>
    /// <param name="pictureWidth">The picture's width, px.</param>
    /// <param name="pictureHeight">Its height, px.</param>
    /// <param name="absent">The pixels that hold no picture (<see cref="Image.AbsentPixels"/>).</param>
    /// <param name="lightOf">Its pixels.</param>
    /// <param name="widest">The widest structure that counts, px; one past <see cref="MostWidthOf"/> counts as that.</param>
    /// <param name="found">Takes two numbers for each cell. The first is the natural logarithm of its light over the light round it, the mean over the sizes: 0 where it is not darker, -0.36 in a lane at 70 %.
    /// The second is how bright the light round it is, the mean over the sizes; 0 where the cell holds no picture.</param>
    internal static void Find(int pictureWidth, int pictureHeight, BitMatrix? absent, LightOfRows lightOf, int widest, Memory<float> found)
    {
        var (width, height) = GridOf(pictureWidth, pictureHeight);
        var count = width * height;
        using var lightBlock = ScratchMemory.Rent<float>(count);
        using var smoothBlock = ScratchMemory.Rent<float>(count);
        using var filledBlock = ScratchMemory.Rent<float>(count);
        using var spareBlock = ScratchMemory.Rent<float>(count);
        var (light, smooth, filled, spare) = (lightBlock.AsMemory(), smoothBlock.AsMemory(), filledBlock.AsMemory(), spareBlock.AsMemory());
        found.Span[..(2 * count)].Clear();

        ReadCells(pictureWidth, pictureHeight, absent, lightOf, light, width, height);
        TakeStarsOff(light, smooth, filled, spare.Span, width, height);
        if (!TryGetSky(light.Span, spare.Span, out var sky))
        {
            return;
        }

        EvenOut(light, smooth, spare, width, height, float.PositiveInfinity);
        var least = Noises * NoiseOf(light.Span, width, height, spare.Span);
        var radii = RadiiOf(Math.Min(widest, MostWidthOf(pictureWidth, pictureHeight)));
        foreach (var radius in radii)
        {
            GreyMorphology.Close(smooth.Span, width, height, radius, spare.Span);
            GreyMorphology.Close(light.Span, width, height, radius, filled.Span);
            ParallelFor.RunBands(height, (from, to) => Count(light.Span, spare.Span, filled.Span, found.Span, (from * width)..(to * width), least, sky, 1f / radii.Length));
        }
    }

    /// <summary>The discs' radii for structures up to <paramref name="widest"/> pixels, in cells: five from the widest down to a quarter of it, or as many as are wide enough to hold something.</summary>
    internal static ImmutableArray<int> RadiiOf(int widest)
    {
        var radii = ImmutableArray.CreateBuilder<int>(Sizes);
        for (var size = 0; size < Sizes; size++)
        {
            var radius = (int)MathF.Round(widest / (2f * Cell) * MathF.Pow(2f, -size / 2f));
            if (radius >= LeastRadius && !radii.Contains(radius))
            {
                radii.Add(radius);
            }
        }

        return radii.DrainToImmutable();
    }

    // Each cell is the median of its pixels, and no less than black; NaN where the cell holds no picture.
    private static void ReadCells(int pictureWidth, int pictureHeight, BitMatrix? absent, LightOfRows lightOf, Memory<float> cells, int width, int height)
        => ParallelFor.RunBands(height, (from, to) =>
        {
            using var rowBlock = ScratchMemory.Rent<float>(Cell * pictureWidth);
            var light = rowBlock.AsSpan();
            var into = cells.Span;
            Span<float> pixels = stackalloc float[Cell * Cell];
            for (var row = from; row < to; row++)
            {
                var top = row * Cell;
                var rows = Math.Min(Cell, pictureHeight - top);
                lightOf(top, rows, light[..(rows * pictureWidth)]);
                for (var column = 0; column < width; column++)
                {
                    var n = 0;
                    for (var y = 0; y < rows; y++)
                    {
                        for (var x = column * Cell; x < Math.Min((column + 1) * Cell, pictureWidth); x++)
                        {
                            if (absent is { } ring && ring[top + y, x])
                            {
                                continue;
                            }

                            var value = light[(y * pictureWidth) + x];
                            if (float.IsFinite(value))
                            {
                                pixels[n++] = value;
                            }
                        }
                    }

                    into[(row * width) + column] = n == 0 ? float.NaN : MathF.Max(Black, StatisticsHelper.MedianFast(pixels[..n]));
                }
            }
        });

    // The opening leaves plates as wide as its disc, which differ by what the sky differs by. Evened out it has none, and a cell that is darker than it is read as it is.
    private static void TakeStarsOff(Memory<float> light, Memory<float> even, Memory<float> opened, Span<float> spare, int width, int height)
    {
        GreyMorphology.Open(light.Span, width, height, StarRadius, opened.Span);
        var step = Noises * NoiseOf(opened.Span, width, height, spare);
        EvenOut(opened, even, opened, width, height, step);
        var cells = light.Span;
        var most = even.Span;
        for (var i = 0; i < cells.Length; i++)
        {
            cells[i] = MathF.Min(cells[i], most[i]);
        }
    }

    // Three times over, each cell becomes the mean of itself and the eight round it. One that is darker by more than a step counts as a step darker, or a dark edge would spread over what lies beside it; one that
    // holds no picture counts as the cell itself. The plane to work in may be the one that is read.
    private static void EvenOut(ReadOnlyMemory<float> from, Memory<float> to, Memory<float> between, int width, int height, float step)
    {
        EvenOutOnce(from, to, width, height, step);
        EvenOutOnce(to, between, width, height, step);
        EvenOutOnce(between, to, width, height, step);
    }

    private static void EvenOutOnce(ReadOnlyMemory<float> from, Memory<float> to, int width, int height, float step)
        => ParallelFor.RunBands(height, (first, last) =>
        {
            var cells = from.Span;
            var even = to.Span;
            for (var y = first; y < last; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var own = cells[(y * width) + x];
                    var sum = 0f;
                    for (var row = y - 1; row <= y + 1; row++)
                    {
                        for (var column = x - 1; column <= x + 1; column++)
                        {
                            var beside = row >= 0 && row < height && column >= 0 && column < width ? cells[(row * width) + column] : float.NaN;
                            sum += float.IsNaN(beside) ? own : MathF.Max(beside, own - step);
                        }
                    }

                    even[(y * width) + x] = sum / 9;
                }
            }
        });

    // The sky is as bright as the darkest quarter's brightest cell.
    private static bool TryGetSky(ReadOnlySpan<float> light, Span<float> spare, out float sky)
    {
        var n = 0;
        foreach (var value in light)
        {
            if (!float.IsNaN(value))
            {
                spare[n++] = value;
            }
        }

        sky = n == 0 ? 0 : StatisticsHelper.NthSmallest(spare[..n], n / 4);
        return n > 0;
    }

    // How far two cells of plain sky differ: what the darker half of the picture shows between cells some way apart. The sky's own mottles are in it, and are to be. Cells that were clipped to black differ by
    // nothing and say nothing.
    private static float NoiseOf(ReadOnlySpan<float> light, int width, int height, Span<float> spare)
    {
        var n = 0;
        foreach (var value in light)
        {
            if (value > Black)
            {
                spare[n++] = value;
            }
        }

        var middle = n == 0 ? 0 : StatisticsHelper.NthSmallest(spare[..n], n / 2);
        n = 0;
        for (var y = 0; y < height; y++)
        {
            for (var x = Apart; x < width; x++)
            {
                var i = (y * width) + x;
                if (light[i] > Black && light[i] < middle && light[i - Apart] > Black)
                {
                    spare[n++] = light[i] - light[i - Apart];
                }
            }
        }

        return n == 0 ? 0 : StatisticsHelper.MAD_TO_SD * StatisticsHelper.MedianAndMad(spare[..n]).Mad / MathF.Sqrt(2);
    }

    // light: the cells as they are; filledSmooth and filled: what their smoothed copy and they themselves are filled up to.
    private static void Count(ReadOnlySpan<float> light, ReadOnlySpan<float> filledSmooth, ReadOnlySpan<float> filled, Span<float> found, Range cells, float least, float sky, float share)
    {
        var (start, length) = cells.GetOffsetAndLength(light.Length);
        for (var i = start; i < start + length; i++)
        {
            var own = light[i];
            if (float.IsNaN(own))
            {
                continue;
            }

            var round = MathF.Max(own, MathF.Min(filledSmooth[i], filled[i]));
            var standsOut = Math.Clamp(MathF.Max(round - sky, sky - own) / ((0.5f * sky) + Black), 0f, 1f);
            found[2 * i] += MathF.Log(MathF.Max(MathF.Min(own + least, round), LeastShare * round) / round) * standsOut * share;
            found[(2 * i) + 1] += round * share;
        }
    }
}
