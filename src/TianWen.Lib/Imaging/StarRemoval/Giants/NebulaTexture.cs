using System;
using System.Collections.Generic;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>
/// How a nebula changes from place to place: the further apart two places are, the less alike, and along its wisps they stay alike for
/// longer than across them. A nebula has nearly one colour everywhere, so where it is brighter in one colour it is in the others.
/// </summary>
/// <param name="Together">Per pair of colours, how far two places a long way apart go off the nebula's middle value together: for a
/// colour with itself the square of a Gaussian's sigma.</param>
/// <param name="AlongPx">How far apart two places along a wisp are hardly alike any more.</param>
/// <param name="AcrossPx">The same across a wisp.</param>
/// <param name="Turn">The direction the wisps run in, radians from right over down.</param>
internal sealed record NebulaTexture(double[][] Together, double AlongPx, double AcrossPx, double Turn)
{
    // The nebula is read this far from the star: nearer the star's own light is too uneven, further out it may be another nebula.
    private const double FromPx = 55, ToPx = 190;

    // Read in cells of this many pixels with at least so many of them known, and held against each other up to so many cells apart.
    private const int CellPx = 4, FewestInACell = 10, MostCellsApart = 8;

    // So many pairs of cells, and so many ways of being apart, say something.
    private const int FewestPairs = 200, FewestWays = 12;

    // How far a nebula stays alike without a direction of its own; the wisps' length and breadth lie either side of it.
    private const double AlikePx = 60;

    private const int Turns = 12;

    // How many times longer than broad the wisps may be.
    private static readonly double[] Ratios = [1, 1.4, 2, 2.8, 4, 5.6];

    /// <summary>How far two places a long way apart differ from the nebula's middle value in a colour, as a Gaussian's sigma.</summary>
    public double HeightOf(int channel) => Math.Sqrt(Together[channel][channel]);

    /// <summary>How alike a place is with each of others, by how far across and down they are from it: 1 for the place itself, 0 for one that has
    /// nothing to do with it.</summary>
    public void Alike(double x, double y, ReadOnlySpan<double> xs, ReadOnlySpan<double> ys, Span<double> alike)
    {
        var (sin, cos) = Math.SinCos(Turn);
        var (alongX, alongY, acrossX, acrossY) = (cos / AlongPx, sin / AlongPx, -sin / AcrossPx, cos / AcrossPx);
        for (var k = 0; k < alike.Length; k++)
        {
            var (dx, dy) = (xs[k] - x, ys[k] - y);
            var (along, across) = ((dx * alongX) + (dy * alongY), (dx * acrossX) + (dy * acrossY));
            // The distance to the power of one and a half: a nebula is rough at every size.
            var distance = Math.Sqrt((along * along) + (across * across));
            alike[k] = Math.Exp(-distance * Math.Sqrt(distance));
        }
    }

    /// <summary>
    /// The texture that fits best what the photo shows round the star: how much two places differ, by how far and which way they are
    /// apart. It is never lower than the noise. Without enough to see it is that, alike in every direction, and no two colours go together.
    /// </summary>
    /// <param name="photo">The window without the star's light, a plane per colour, in the sky's noises.</param>
    /// <param name="known">Where that can be used.</param>
    /// <param name="window">The window about the star.</param>
    public static NebulaTexture Read(float[][] photo, bool[] known, GiantWindow window)
    {
        var count = window.Side / CellPx;
        var cells = Array.ConvertAll(photo, plane => Cells(plane, known, window, count));
        var (xs, ys, says) = (new List<double>(), new List<double>(), new List<double>());
        var pairs = new List<(int One, int Other, List<double> Differs)>();
        for (var c = 0; c < photo.Length; c++)
        {
            for (var d = 0; d <= c; d++)
            {
                pairs.Add((c, d, []));
            }
        }

        // What the noise adds to half the square of a difference: twice what a cell's pixels would leave were each on its own, for a photo's
        // grain is a few pixels wide.
        const double noise = 2 / (.75 * CellPx * CellPx);
        var differences = Array.ConvertAll(photo, _ => new List<float>(count * count));
        for (var dy = 0; dy <= MostCellsApart; dy++)
        {
            for (var dx = -MostCellsApart; dx <= MostCellsApart; dx++)
            {
                if ((dy == 0 && dx <= 0) || (dx * dx) + (dy * dy) > MostCellsApart * MostCellsApart)
                {
                    continue;
                }
                Differences(cells, count, dx, dy, differences);
                if (differences[0].Count <= FewestPairs)
                {
                    continue;
                }
                xs.Add(dx * CellPx);
                ys.Add(dy * CellPx);
                // The nearer two cells are, the more they say of a nebula that is to be carried on over a few cells.
                says.Add(Math.Sqrt(differences[0].Count) / (CellPx * Math.Sqrt((dx * dx) + (dy * dy))));
                foreach (var (one, other, differs) in pairs)
                {
                    // What two colours have in common is a quarter of what their sum differs by more than their difference does.
                    differs.Add(one == other
                        ? (Square(differences[one], differences[one], 0) / 2) - noise
                        : (Square(differences[one], differences[other], 1) - Square(differences[one], differences[other], -1)) / 8);
                }
            }
        }

        var together = Array.ConvertAll(photo, _ => new double[photo.Length]);
        for (var c = 0; c < together.Length; c++)
        {
            together[c][c] = 1;
        }
        var (along, across, turned) = (AlikePx, AlikePx, 0.0);
        if (says.Count >= FewestWays)
        {
            var least = double.MaxValue;
            var alike = new double[says.Count];
            foreach (var ratio in Ratios)
            {
                for (var turn = 0; turn < (ratio > 1 ? Turns : 1); turn++)
                {
                    var tried = new NebulaTexture([], AlikePx * Math.Sqrt(ratio), AlikePx / Math.Sqrt(ratio), turn * Math.PI / Turns);
                    tried.Alike(0, 0, CollectionsMarshal.AsSpan(xs), CollectionsMarshal.AsSpan(ys), alike);
                    var found = pairs.ConvertAll(pair => Fit(alike, CollectionsMarshal.AsSpan(says), CollectionsMarshal.AsSpan(pair.Differs), pair.One == pair.Other));
                    var off = 0.0;
                    for (var k = 0; k < found.Count; k++)
                    {
                        // Each colour's height says as much as another's; what they have in common is read, not asked.
                        off += pairs[k].One == pairs[k].Other ? found[k].Off : 0;
                    }
                    if (off < least)
                    {
                        (least, along, across, turned) = (off, tried.AlongPx, tried.AcrossPx, tried.Turn);
                        for (var k = 0; k < found.Count; k++)
                        {
                            var (one, other, _) = pairs[k];
                            together[one][other] = together[other][one] = one == other ? Math.Max(found[k].Square, 1) : found[k].Square;
                        }
                    }
                }
            }
        }
        return new NebulaTexture(Possible(together), along, across, turned);
    }

    // The height that fits what the pairs of cells differ by, and how far off that stays, as a share of what there is to fit.
    private static (double Square, double Off) Fit(ReadOnlySpan<double> alike, ReadOnlySpan<double> says, ReadOnlySpan<double> differs, bool isASquare)
    {
        var (own, both, all) = (0.0, 0.0, 0.0);
        for (var k = 0; k < alike.Length; k++)
        {
            var model = 1 - alike[k];
            (own, both, all) = (own + (says[k] * model * model), both + (says[k] * model * differs[k]), all + (says[k] * differs[k] * differs[k]));
        }
        var square = isASquare ? Math.Max(both / own, 0) : both / own;
        var off = 0.0;
        for (var k = 0; k < alike.Length; k++)
        {
            var miss = differs[k] - (square * (1 - alike[k]));
            off += says[k] * miss * miss;
        }
        return (square, off / Math.Max(all, 1e-9));
    }

    // The middle square of a list plus so many times another, as the square of a Gaussian's sigma: a few cells on a star do not count.
    private static double Square(List<float> one, List<float> other, float times)
    {
        const double middleOfSquares = .455;
        var squares = new float[one.Count];
        TensorPrimitives.MultiplyAdd(CollectionsMarshal.AsSpan(other), times, CollectionsMarshal.AsSpan(one), squares);
        TensorPrimitives.Multiply(squares, squares, squares);
        return StatisticsHelper.MedianFast(squares.AsSpan()) / middleOfSquares;
    }

    // What every two cells so far apart differ by, in each colour: the same pairs in all.
    private static void Differences(float[][] cells, int count, int dx, int dy, List<float>[] differences)
    {
        foreach (var own in differences)
        {
            own.Clear();
        }
        for (var y = 0; y + dy < count; y++)
        {
            for (var x = Math.Max(0, -dx); x < count - Math.Max(0, dx); x++)
            {
                var (from, to) = ((y * count) + x, ((y + dy) * count) + x + dx);
                if (float.IsFinite(cells[0][from] - cells[0][to]))
                {
                    for (var c = 0; c < cells.Length; c++)
                    {
                        differences[c].Add(cells[c][from] - cells[c][to]);
                    }
                }
            }
        }
    }

    // What the colours have in common was read pair by pair, and all of it together may be more than there can be. All give way alike until
    // it can be.
    private static double[][] Possible(double[][] together)
    {
        const double most = .99, step = .01, least = .01;
        var count = together.Length;
        double Alike(int c, int d, double share)
            => c == d ? 1 - least : share * Math.Clamp(together[c][d] / Math.Sqrt(together[c][c] * together[d][d]), -most, most);
        var share = 1.0;
        while (share > 0 && !IsPossible(share))
        {
            share = Math.Max(share - step, 0);
        }
        var result = new double[count][];
        for (var c = 0; c < count; c++)
        {
            result[c] = new double[count];
            for (var d = 0; d < count; d++)
            {
                result[c][d] = c == d ? together[c][c] : Alike(c, d, share) * Math.Sqrt(together[c][c] * together[d][d]);
            }
        }
        return result;

        bool IsPossible(double tried)
        {
            // It is where the matrix is the product of a triangle with itself.
            var triangle = new double[count, count];
            for (var c = 0; c < count; c++)
            {
                for (var d = 0; d <= c; d++)
                {
                    var rest = Alike(c, d, tried);
                    for (var k = 0; k < d; k++)
                    {
                        rest -= triangle[c, k] * triangle[d, k];
                    }
                    if (c == d && !(rest > 0))
                    {
                        return false;
                    }
                    triangle[c, d] = c == d ? Math.Sqrt(rest) : rest / triangle[d, d];
                }
            }
            return true;
        }
    }

    // The mean of each cell, no number for one with too little to read.
    private static float[] Cells(float[] photo, bool[] known, GiantWindow window, int count)
    {
        var (sums, pixels) = (new double[count * count], new int[count * count]);
        for (var i = 0; i < photo.Length; i++)
        {
            var (x, y) = (i % window.Side / CellPx, i / window.Side / CellPx);
            if (known[i] && x < count && y < count && window.Distance[i] is > (float)FromPx and < (float)ToPx)
            {
                sums[(y * count) + x] += photo[i];
                pixels[(y * count) + x]++;
            }
        }
        var cells = new float[sums.Length];
        for (var k = 0; k < cells.Length; k++)
        {
            cells[k] = pixels[k] >= FewestInACell ? (float)(sums[k] / pixels[k]) : float.NaN;
        }
        return cells;
    }
}
