using System;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>What a photo's bright stars say together of its telescope's spikes (<see cref="SharedSpikes"/>).</summary>
public class SharedSpikesTests(ITestOutputHelper output)
{
    private const int Size = 600;

    // The heights of the drawn stars, noises.
    private static readonly double[] StarHeights = [90_000, 60_000, 40_000, 30_000, 25_000, 20_000, 15_000, 12_000, 10_000];

    // A photo's own light of a star of height one along a spike and beside it.
    private static double Spike(double along, double across) => along <= 0 ? 0.0 : 6e-4 * Math.Exp(-along / 14.0) * Math.Exp(-across * across / 4.5);

    // Nine stars on noise and on the edge of a bright nebula that runs through the photo, with small stars beside them; only the light that is not the same all
    // round a star is drawn, which is all that is read. Each star has a share of the spikes, all of them the whole of it where nothing is said.
    private static (float[][] Planes, BrightStar[] Stars) Photo(double[] degrees, double noise = 1.0, int channels = 1, double[]? shares = null)
    {
        var rng = new Random(5);
        var stars = StarHeights.Select((h, i) => (X: 100.3 + (200.0 * (i % 3)), Y: 99.6 + (200.0 * (i / 3)), Height: h, Share: shares?[i] ?? 1.0)).ToArray();
        var small = Enumerable.Range(0, 200).Select(_ => (X: rng.NextDouble() * Size, Y: rng.NextDouble() * Size, Height: 5.0 + (rng.NextDouble() * 200.0))).ToArray();
        var planes = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            planes[c] = new float[Size * Size];
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    var value = 1000.0 + (30.0 / (1.0 + Math.Exp(-((0.3 * x) + y - 380.0) / 4.0))) + (noise * Gaussian(rng));
                    foreach (var star in stars)
                    {
                        foreach (var d in degrees)
                        {
                            var (sin, cos) = Math.SinCos(double.DegreesToRadians(d));
                            var (dx, dy) = (x - star.X, y - star.Y);
                            value += (c + 1.0) * star.Height * star.Share * Spike((dx * cos) + (dy * sin), (dy * cos) - (dx * sin));
                        }
                    }
                    foreach (var s in small)
                    {
                        var r2 = ((x - s.X) * (x - s.X)) + ((y - s.Y) * (y - s.Y));
                        value += r2 < 100.0 ? s.Height * Math.Exp(-r2 / 3.0) : 0.0;
                    }
                    planes[c][(y * Size) + x] = (float)value;
                }
            }
        }
        return (planes, [.. stars.Select(s => new BrightStar(s.X, s.Y, [.. Enumerable.Range(1, channels).Select(c => c * s.Height)], s.Height * (channels + 1) / 2.0, noise))]);
    }

    private static double Gaussian(Random rng) => Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble());

    [Theory]
    [InlineData(20.0, 110.0, 200.0, 290.0)]
    [InlineData(358.0, 88.0, 178.0, 268.0)]
    [InlineData(20.0, 200.0)]
    [InlineData(10.0, 70.0, 130.0, 190.0, 250.0, 310.0)]
    public void TheyPointWhereTheTelescopesDoAndHaveTheirLight(params double[] degrees)
    {
        using var asNaN = ScratchMemory.HoldStartsAsNaN();
        var (planes, stars) = Photo(degrees, channels: 2);

        var spikes = SharedSpikes.Read(planes, Size, Size, absent: null, stars, TestContext.Current.CancellationToken).ShouldNotBeNull();

        output.WriteLine($"{string.Join(", ", spikes.Degrees.Select(static d => d.ToString("F1")))} degrees, out to {spikes.ReachPx} px");
        spikes.Degrees.Length.ShouldBe(degrees.Length);
        foreach (var d in degrees)
        {
            spikes.Degrees.Min(found => Math.Abs(Math.IEEERemainder(found - d, 360.0))).ShouldBeLessThan(1.0);
            var (sin, cos) = Math.SinCos(double.DegreesToRadians(d));
            for (var c = 0; c < 2; c++)
            {
                // Between six spikes hardly a place 12 px out is without their light, which is what they are read against.
                foreach (var (along, within) in new[] { (12.0, 0.25), (20.0, 0.2), (30.0, 0.25), (40.0, 0.4) })
                {
                    var read = spikes.At(c, along * cos, along * sin);
                    output.WriteLine($"{d} degrees, colour {c}, {along} px: {read * 1e5:F1} for a height of 100,000, drawn with {Spike(along, 0.0) * 1e5:F1}");
                    (read / Spike(along, 0.0)).ShouldBe(1.0, within);
                }
                spikes.At(c, (20.0 * cos) - (8.0 * sin), (20.0 * sin) + (8.0 * cos)).ShouldBeLessThan(0.05 * Spike(20.0, 0.0));
            }
        }
    }

    [Fact]
    public void ATelescopeWithoutThemHasNoneThoughANebulasEdgeRunsPastItsStars()
    {
        var (planes, stars) = Photo([]);

        SharedSpikes.Read(planes, Size, Size, absent: null, stars, TestContext.Current.CancellationToken).ShouldBeNull();
    }

    /// <summary>Beside an off-axis guider's prism a few stars have a line of light that the photo's others have not, and may be the highest of all.</summary>
    [Theory]
    [InlineData(false, new[] { 1.0, 0.6, 3.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0 })]
    [InlineData(true, new[] { 0.6, 1.1, 0.8, 1.0, 0.7, 1.2, 0.8, 1.0, 0.9 })]
    public void WhatOnlyAFewOfTheHighestStarsHaveIsNotShared(bool isShared, double[] shares)
    {
        var (planes, stars) = Photo([90.0, 270.0], shares: shares);

        var spikes = SharedSpikes.Read(planes, Size, Size, absent: null, stars, TestContext.Current.CancellationToken);

        (spikes is not null).ShouldBe(isShared);
    }

    [Fact]
    public void TooFewStarsSayNothing()
    {
        var (planes, stars) = Photo([20.0, 110.0, 200.0, 290.0]);

        SharedSpikes.Read(planes, Size, Size, absent: null, stars[..(SharedSpikes.LeastStars - 1)], TestContext.Current.CancellationToken).ShouldBeNull();
    }
}
