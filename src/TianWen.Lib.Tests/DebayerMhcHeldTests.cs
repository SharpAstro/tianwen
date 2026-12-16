using System;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>#2787: MHC draws a checkerboard of dark pixels round a small bright star, and held between its neighbours it does not.</summary>
[Collection("Imaging")]
public sealed class DebayerMhcHeldTests
{
    private const int Size = 41, Centre = Size / 2;
    private const float Sky = 1000f, Peak = 20000f;

    /// <summary>A white star 1.7 px wide on a flat sky, at four places on the mosaic and both phases of a row: MHC falls below the
    /// sky by 5 percent of the peak or more somewhere round it, and held never falls below it.</summary>
    [Theory]
    [InlineData(0.0, 0.0, 0)]
    [InlineData(0.5, 0.0, 0)]
    [InlineData(0.5, 0.5, 0)]
    [InlineData(0.0, 0.0, 1)]
    public async Task ASmallStarHasNoDarkRing(double dx, double dy, int offsetX)
    {
        var ct = TestContext.Current.CancellationToken;
        var mosaic = Star(dx, dy, offsetX);
        var mhc = await mosaic.DebayerAsync(DebayerAlgorithm.MHC, cancellationToken: ct);
        var held = await mosaic.DebayerAsync(DebayerAlgorithm.MHCHeld, cancellationToken: ct);
        Lowest(mhc).ShouldBeLessThan(Sky - (0.05f * Peak));
        Lowest(held).ShouldBeGreaterThan(Sky - 1f);
    }

    /// <summary>Over the star's places on the mosaic, as a dithered stack sees it, each colour's light is the star's own.</summary>
    [Fact]
    public async Task OverTheMosaicsPlacesTheStarKeepsItsLight()
    {
        var kept = new double[3];
        var places = 0;
        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++, places++)
            {
                var (dx, dy) = ((x / 4.0) - 1.0, (y / 4.0) - 1.0);
                var held = await Star(dx, dy, 0).DebayerAsync(DebayerAlgorithm.MHCHeld, cancellationToken: TestContext.Current.CancellationToken);
                for (var c = 0; c < 3; c++)
                {
                    var sum = 0.0;
                    foreach (var v in held.GetChannelSpan(c))
                    {
                        sum += v - Sky;
                    }
                    kept[c] += sum / (Peak * 2.0 * Math.PI * Sigma * Sigma);
                }
            }
        }
        for (var c = 0; c < 3; c++)
        {
            (kept[c] / places).ShouldBe(1.0, 0.08, $"channel {c}");
        }
    }

    /// <summary>The photosites themselves are never touched, and a sky flat in each colour is itself.</summary>
    [Fact]
    public async Task AFlatSkyIsItself()
    {
        var plane = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                plane[y, x] = (y & 1) != (x & 1) ? 800f : (y & 1) == 0 ? 300f : 500f;
            }
        }
        var rgb = await Mosaic(plane, 0).DebayerAsync(DebayerAlgorithm.MHCHeld, cancellationToken: TestContext.Current.CancellationToken);
        foreach (var (c, level) in new[] { (0, 300f), (1, 800f), (2, 500f) })
        {
            foreach (var v in rgb.GetChannelSpan(c))
            {
                v.ShouldBe(level, 1e-2f);
            }
        }
    }

    /// <summary>On a gentle slope MHC already lies between its neighbours, and held is MHC to the bit away from the mirrored border.</summary>
    [Fact]
    public async Task OnAGentleSlopeHeldIsMhc()
    {
        var ct = TestContext.Current.CancellationToken;
        var plane = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                plane[y, x] = ((y & 1) != (x & 1) ? 8000f : (y & 1) == 0 ? 3000f : 5000f) + (20f * x) + (12f * y);
            }
        }
        var mhc = await Mosaic(plane, 0).DebayerAsync(DebayerAlgorithm.MHC, cancellationToken: ct);
        var held = await Mosaic(plane, 0).DebayerAsync(DebayerAlgorithm.MHCHeld, cancellationToken: ct);
        for (var c = 0; c < 3; c++)
        {
            for (var y = 2; y < Size - 2; y++)
            {
                for (var x = 2; x < Size - 2; x++)
                {
                    held.GetChannelSpan(c)[(y * Size) + x].ShouldBe(mhc.GetChannelSpan(c)[(y * Size) + x]);
                }
            }
        }
    }

    private static readonly double Sigma = 1.7 / (2.0 * Math.Sqrt(2.0 * Math.Log(2.0)));

    private static Image Star(double dx, double dy, int offsetX)
    {
        var plane = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var (u, v) = (x - Centre - dx, y - Centre - dy);
                plane[y, x] = (float)(Sky + (Peak * Math.Exp(-((u * u) + (v * v)) / (2.0 * Sigma * Sigma))));
            }
        }
        return Mosaic(plane, offsetX);
    }

    private static Image Mosaic(float[,] plane, int offsetX)
        => new([plane], BitDepth.Float32, ushort.MaxValue, 0f, 0f, new ImageMeta { SensorType = SensorType.RGGB, BayerOffsetX = offsetX });

    private static float Lowest(Image rgb)
    {
        var lowest = float.MaxValue;
        for (var c = 0; c < 3; c++)
        {
            foreach (var v in rgb.GetChannelSpan(c))
            {
                lowest = Math.Min(lowest, v);
            }
        }
        return lowest;
    }
}
