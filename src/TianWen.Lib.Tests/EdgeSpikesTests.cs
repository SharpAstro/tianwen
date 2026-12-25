using System;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>The spikes that one bright star has along the sensor's sides, beside an off-axis guider's prism, and the photo's others have not (<see cref="EdgeSpikes"/>, #2939).</summary>
public class EdgeSpikesTests(ITestOutputHelper output)
{
    private const int Side = 240;
    private const double X = 120.3, Y = 118.6;

    // The light that an edge bends into a line: a quarter of it at twice the distance, as wide as a star, and so high 10 px from the star's middle.
    private static double Bent(double along, double beside, double height) => height * 100.0 / Math.Max(along * along, 9.0) * Math.Exp(-beside * beside / 2.4);

    private static double Gaussian(Random rng) => Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble());

    // A bright star with its round light on a sky that rises to the right, and what lies about it: light by how far right of and under its middle.
    private static (float[][] Planes, BrightStar Star) Photo(Func<double, double, double> about, int channels = 1)
    {
        var rng = new Random(5);
        var planes = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            planes[c] = new float[Side * Side];
            for (var y = 0; y < Side; y++)
            {
                for (var x = 0; x < Side; x++)
                {
                    var (dx, dy) = (x - X, y - Y);
                    var round = 40_000.0 * Math.Pow(1.0 + (((dx * dx) + (dy * dy)) / 6.0), -2.5);
                    planes[c][(y * Side) + x] = (float)(1000.0 + (0.1 * x) + ((c + 1.0) * (round + about(dx, dy))) + Gaussian(rng));
                }
            }
        }
        return (planes, new BrightStar(X, Y, [.. Enumerable.Range(1, channels).Select(static c => c * 40_000.0)], 40_000.0 * (channels + 1) / 2.0, 1.0));
    }

    [Theory]
    [InlineData(true, 0.0, 30.0, 25.0)]
    [InlineData(true, 0.6, 30.0, 25.0)]
    [InlineData(false, 0.0, 30.0, 25.0)]
    [InlineData(false, -0.6, 60.0, 90.0)]
    [InlineData(true, 0.0, 8.0, 8.0)]
    public void ALineOnBothSidesAlongTheSensorsSideIsReadWithItsLight(bool isUpright, double tilt, double before, double after)
    {
        using var asNaN = ScratchMemory.HoldStartsAsNaN();
        var slope = Math.Tan(double.DegreesToRadians(tilt));
        double Drawn(double dx, double dy)
        {
            var (along, beside) = isUpright ? (dy, dx - (slope * dy)) : (dx, dy - (slope * dx));
            return Bent(along, beside, along < 0 ? before : after);
        }
        var (planes, star) = Photo(Drawn, channels: 2);

        var spikes = EdgeSpikes.Read(planes, Side, Side, absent: null, star, shared: []).ShouldNotBeNull();

        spikes.Count.ShouldBe(1);
        foreach (var along in new[] { -30.0, -18.0, -11.0, 11.0, 18.0, 30.0 })
        {
            var (dx, dy) = isUpright ? (slope * along, along) : (along, slope * along);
            for (var c = 0; c < planes.Length; c++)
            {
                var (read, drawn) = (spikes.At(c, dx, dy), (c + 1.0) * Drawn(dx, dy));
                output.WriteLine($"colour {c}, {along} px: {read:F1} noises, drawn with {drawn:F1}");
                read.ShouldBe(drawn, Math.Max(1.5, 0.12 * drawn));
            }
            var (wideX, wideY) = isUpright ? (dx + 5.0, dy) : (dx, dy + 5.0);
            spikes.At(0, wideX, wideY).ShouldBe(0.0, "it is as wide as a star");
        }
    }

    /// <summary>What all of a photo's stars have is out before one of them is asked, and what is left along it is by how much this star's is unlike the others'.</summary>
    [Theory]
    [InlineData(87.0, 177.0, false)]
    [InlineData(177.0, 177.0, true)]
    [InlineData(45.0, 135.0, true)]
    public void AlongASideThatASharedSpikeRunsAlongNoneIsAskedFor(double one, double other, bool isAsked)
    {
        var (planes, star) = Photo(static (dx, dy) => Bent(dy, dx, 25.0));

        (EdgeSpikes.Read(planes, Side, Side, absent: null, star, shared: [one, other]) is not null).ShouldBe(isAsked);
    }

    /// <summary>A burnt-out star's middle is often told half a pixel off, and what is left of its round light then hid the line of a star of the Rosette photo.</summary>
    [Theory]
    [InlineData(0.5, -0.5)]
    [InlineData(-0.6, 0.4)]
    [InlineData(0.0, 0.7)]
    public void ALineIsReadWithItsLightWhereTheStarsMiddleIsToldOff(double offX, double offY)
    {
        var (planes, star) = Photo(static (dx, dy) => Bent(dy, dx, 8.0));

        var spikes = EdgeSpikes.Read(planes, Side, Side, absent: null, star with { X = X + offX, Y = Y + offY }, shared: []).ShouldNotBeNull();

        foreach (var along in new[] { -30.0, -18.0, -11.0, 11.0, 18.0, 30.0 })
        {
            var read = spikes.At(0, -offX, along - offY);
            output.WriteLine($"{along} px: {read:F1} noises, drawn with {Bent(along, 0.0, 8.0):F1}");
            read.ShouldBe(Bent(along, 0.0, 8.0), Math.Max(1.5, 0.12 * Bent(along, 0.0, 8.0)));
        }
    }

    /// <summary>Just past a burnt top the first rows can stand several noises low, as both of the Rosette photo's stars with a line have them.</summary>
    [Fact]
    public void ALineIsReadWhereItsFirstRowsStandLow()
    {
        var (planes, star) = Photo(static (dx, dy) => Bent(dy, dx, 20.0) - (dy > 8.0 && dy < 12.5 && Math.Abs(dx) < 1.5 ? 14.0 : 0.0));

        var spikes = EdgeSpikes.Read(planes, Side, Side, absent: null, star, shared: []).ShouldNotBeNull();

        foreach (var along in new[] { -20.0, 20.0 })
        {
            output.WriteLine($"{along} px: {spikes.At(0, 0.0, along):F1} noises, drawn with {Bent(along, 0.0, 20.0):F1}");
            spikes.At(0, 0.0, along).ShouldBe(Bent(along, 0.0, 20.0), 1.5);
        }
    }

    /// <summary>Nebula that rises across the star stands over one side of its column and not over the other, as beside the Trapezium on a photo of Orion.</summary>
    [Fact]
    public void GroundThatRisesAcrossTheStarIsNoLine()
    {
        // Its first rows stand low on one half, so that it is not refused from 9 px and the second look is asked.
        var (planes, star) = Photo(static (dx, dy) => dx > -2.0 ? Bent(dy, 0.0, 30.0) - (dy > 8.0 && dy < 12.5 ? 20.0 : 0.0) : 0.0);

        EdgeSpikes.Read(planes, Side, Side, absent: null, star, shared: []).ShouldBeNull();
    }

    /// <summary>A star of the Horsehead photo has nebula that rises along the upper half of its line.</summary>
    [Fact]
    public void ALineWithNebulaRisingFurtherOutAlongOneHalfIsKept()
    {
        var (planes, star) = Photo(static (dx, dy) => Bent(dy, dx, 20.0) + (8.0 * Math.Clamp((-dy - 20.0) / 10.0, 0.0, 1.0) * Math.Exp(-dx * dx / 2.4)));

        var spikes = EdgeSpikes.Read(planes, Side, Side, absent: null, star, shared: []).ShouldNotBeNull();

        spikes.At(0, 0.0, 14.0).ShouldBe(Bent(14.0, 0.0, 20.0), 1.5);
    }

    /// <summary>A ray that is not along the sensor's side has more light on both sides of the star, a line with a neighbour close beside it on one.</summary>
    [Fact]
    public void ANeighbourCloseBesideItHidesNoLine()
    {
        var (planes, star) = Photo(static (dx, dy) => Bent(dy, dx, 20.0) + (150.0 * Math.Exp(-(((dx - 3.0) * (dx - 3.0)) + ((dy - 24.0) * (dy - 24.0))) / 2.4)));

        var spikes = EdgeSpikes.Read(planes, Side, Side, absent: null, star, shared: []).ShouldNotBeNull();

        output.WriteLine($"14 px over the star {spikes.At(0, 0.0, -14.0):F1} noises, under it {spikes.At(0, 0.0, 14.0):F1}, drawn with {Bent(14.0, 0.0, 20.0):F1}; at the neighbour {spikes.At(0, 3.0, 24.0):F1}");
        spikes.At(0, 0.0, -14.0).ShouldBe(Bent(14.0, 0.0, 20.0), 1.5);
        spikes.At(0, 0.0, 14.0).ShouldBe(Bent(14.0, 0.0, 20.0), 1.5);
        spikes.At(0, 3.0, 24.0).ShouldBeLessThan(2.0);
    }

    /// <summary>A star of the Sculptor photo has a small one on its line, 38 px out. It hides no line, and its light is no part of what the line has there and nearer in.</summary>
    [Theory]
    [InlineData(20.0, 60.0)]
    [InlineData(38.0, 60.0)]
    [InlineData(38.0, 250.0)]
    [InlineData(52.0, 60.0)]
    public void ASmallStarOnTheLineHidesItNotAndIsNoPartOfIt(double at, double height)
    {
        var (planes, star) = Photo((dx, dy) => Bent(dy, dx, 20.0) + (height * Math.Exp(-((dx * dx) + ((dy - at) * (dy - at))) / 2.4)));

        var spikes = EdgeSpikes.Read(planes, Side, Side, absent: null, star, shared: []).ShouldNotBeNull();

        foreach (var along in new[] { -30.0, -14.0, 14.0, at - 6.0, at, at + 6.0 })
        {
            output.WriteLine($"{along} px: {spikes.At(0, 0.0, along):F1} noises, the line drawn with {Bent(along, 0.0, 20.0):F1}");
            spikes.At(0, 0.0, along).ShouldBe(Bent(along, 0.0, 20.0), Math.Max(1.5, 0.12 * Bent(along, 0.0, 20.0)));
        }
    }

    /// <summary>
    /// A line is looked for by the three pixels of its middle and taken out by its whole width. With no data two pixels beside it over the star, the look finds it
    /// on both sides and only the lower one has light to take, and an edge's line goes to both.
    /// </summary>
    [Fact]
    public void ALineWithLightToTakeOnOneSideOnlyIsLeft()
    {
        var (planes, star) = Photo(static (dx, dy) => Bent(dy, dx, 25.0));
        EdgeSpikes.Read(planes, Side, Side, absent: null, star, shared: []).ShouldNotBeNull();
        var absent = new BitMatrix(Side, Side);
        for (var y = 0; y < (int)Y - 6; y++)
        {
            absent[y, (int)X + 2] = true;
        }

        EdgeSpikes.Read(planes, Side, Side, absent, star, shared: []).ShouldBeNull();
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("one side")]
    [InlineData("slanted")]
    [InlineData("an iris's ray")]
    [InlineData("a filament")]
    [InlineData("two stars")]
    [InlineData("a wide one")]
    public void WhatIsNoSuchLineIsLeft(string what)
    {
        double Line(double dx, double dy, double degrees, double height)
        {
            var (sin, cos) = Math.SinCos(double.DegreesToRadians(degrees));
            return Bent((dx * cos) + (dy * sin), (dy * cos) - (dx * sin), height);
        }
        double Star(double dx, double dy, double atY) => 60.0 * Math.Exp(-((dx * dx) + ((dy - atY) * (dy - atY))) / 2.4);
        var (planes, star) = Photo((dx, dy) => what switch
        {
            "one side" => dy > 0 ? Line(dx, dy, 90, 30) : 0.0,
            "slanted" => Line(dx, dy, 60, 30),
            "an iris's ray" => Line(dx, dy, 96, 30),
            "a filament" => 15.0 * Math.Exp(-dx * dx / 2.4),
            "two stars" => Star(dx, dy, -19) + Star(dx, dy, 24),
            "a wide one" => 30.0 * 100.0 / Math.Max(dy * dy, 9.0) * Math.Exp(-dx * dx / 20.0),
            _ => 0.0,
        });

        EdgeSpikes.Read(planes, Side, Side, absent: null, star, shared: []).ShouldBeNull();
    }
}
