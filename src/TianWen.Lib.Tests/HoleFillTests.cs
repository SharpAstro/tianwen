using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Shouldly;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

public class HoleFillTests(ITestOutputHelper output)
{
    private const int Size = 260;
    private const int HoleSide = 7;
    private const float Sigma = 0.001f;

    // The slope: how many sigmas the light rises a pixel down, and falls a pixel to the right. Read from the differences of neighbours it is noise:
    // the grain came out over three times too strong.
    [Theory]
    [InlineData(0.0)]
    [InlineData(4.0)]
    public void TheGrainInAHoleIsThePhotosOwnJustRoundIt(double slope)
    {
        // A hundred and sixty holes, as stars' cores leave them. Their grain is read by how far a pixel lies off the middle of its neighbours, which a slope leaves alone.
        var rng = new Random(5);
        var white = Enumerable.Range(0, Size * (Size + 2)).Select(_ => Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble())).ToArray();
        var (plane, holes) = (new float[Size * Size], new BitMatrix(Size, Size));
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                // Neighbours along the row share some of their noise, as a stack's do.
                var at = y * (Size + 2) + x + 1;
                var noise = (0.2 * white[at - 1] + white[at] + 0.2 * white[at + 1]) / Math.Sqrt(1.08);
                plane[y * Size + x] = 0.1f + Sigma * (float)(slope * (y - x) + noise);
                holes[y, x] = IsHoleRow(y) && x is >= 10 and < 250 && (x - 10) % 12 < HoleSide;
            }
        }
        var photos = Grain(plane, holes, inHoles: false);

        HoleFill.Fill([plane], Size, Size, holes, absent: null, fwhm: 2.5, seed: 1, ceiling: null, CancellationToken.None);

        var filled = Grain(plane, holes, inHoles: true);
        output.WriteLine($"slope {slope}: the grain in the holes is {filled / photos:F2} times the photo's");
        (filled / photos).ShouldBeInRange(0.8, 1.35);
    }

    private static bool IsHoleRow(int y) => y is >= 18 and < 242 && (y - 18) % 28 < HoleSide;

    // How far a pixel lies off the middle of the two beside it, over the holes' rows: 1.4826 times the median of it.
    private static double Grain(float[] plane, BitMatrix holes, bool inHoles)
    {
        var off = new List<double>();
        for (var y = 0; y < Size; y++)
        {
            for (var x = 1; x < Size - 1; x++)
            {
                if (IsHoleRow(y) && holes[y, x - 1] == inHoles && holes[y, x] == inHoles && holes[y, x + 1] == inHoles)
                {
                    off.Add(Math.Abs(plane[y * Size + x - 1] - 2.0 * plane[y * Size + x] + plane[y * Size + x + 1]));
                }
            }
        }
        off.Sort();
        return 1.4826 * off[off.Count / 2];
    }
}
