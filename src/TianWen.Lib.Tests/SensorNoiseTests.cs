using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using TianWen.Cli;
using TianWen.Lib.Imaging.Degradation;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>#1241: the grain of a stack of demosaiced frames, drawn the way the stack makes it.</summary>
[Collection("Imaging")]
public sealed class SensorNoiseTests(ITestOutputHelper output)
{
    private const int Size = 256, Square = 16;

    /// <summary>The grain read on empty sky of five demosaiced masters (their medians: next pixel 0.47, 0.36, 0.47 and diagonal 0.28,
    /// 0.11, 0.28 in red, green and blue, red with green 0.11), which nothing here is fitted to, against the drawn grain read the same
    /// way (<see cref="Likeness"/>), and against the one smoothing it takes the place of, which is alike in the three colours.</summary>
    [Fact]
    public void RedAndBlueAreSmootherThanGreenAsInADemosaicedMaster()
    {
        var fields = SensorNoise.Fields(Size, 16, new Random(3), [0.8, 1.0, 0.9]);
        fields.Length.ShouldBe(3);
        foreach (var field in fields)
        {
            field.Average(static v => (double)v).ShouldBe(0.0, 1e-3);
            field.Average(static v => (double)v * v).ShouldBe(1.0, 1e-3);
        }
        (double Next, double Diagonal)[] photo = [(0.47, 0.28), (0.36, 0.11), (0.47, 0.28)];
        for (var c = 0; c < 3; c++)
        {
            var (next, diagonal) = (NextPixel(fields[c]), Likeness(fields[c], fields[c], 1, 1));
            output.WriteLine($"sensor, colour {c}: next {next:F3}, diagonal {diagonal:F3}");
            next.ShouldBe(photo[c].Next, 0.03, $"colour {c}, the next pixel");
            diagonal.ShouldBe(photo[c].Diagonal, 0.03, $"colour {c}, the diagonal");
        }
        var shared = Likeness(fields[0], fields[1], 0, 0);
        var warped = NoiseField.Warped(Size, Size, 16, new Random(3), 0.5);
        output.WriteLine($"red with green {shared:F3}; the one smoothing at 0.5: next {NextPixel(warped):F3}, diagonal {Likeness(warped, warped, 1, 1):F3}");
        shared.ShouldBe(0.11, 0.03, "red with green");
        NextPixel(warped).ShouldBe(0.43, 0.03, "the one smoothing, every colour");
    }

    /// <summary>Only the colours' ratios count, not the unit they are given in, and one seed is one draw.</summary>
    [Fact]
    public void TheUnitOfTheNoiseDoesNotCount()
    {
        var adu = SensorNoise.Fields(32, 4, new Random(9), [160.0, 200.0, 180.0]);
        var unit = SensorNoise.Fields(32, 4, new Random(9), [0.0016, 0.002, 0.0018]);
        var other = SensorNoise.Fields(32, 4, new Random(10), [160.0, 200.0, 180.0]);
        for (var c = 0; c < 3; c++)
        {
            for (var i = 0; i < adu[c].Length; i++)
            {
                unit[c][i].ShouldBe(adu[c][i], 1e-3f);
            }
        }
        other[0].ShouldNotBe(adu[0]);
    }

    [Theory]
    [InlineData(1.0, 1.0)]
    [InlineData(1.0, 0.0, 1.0)]
    [InlineData(1.0, double.NaN, 1.0)]
    public void ANoiseThatIsNoColourSensorsIsRefused(params double[] sigmas)
        => Should.Throw<ArgumentException>(() => SensorNoise.Fields(32, 4, new Random(1), sigmas));

    /// <summary>The command line refuses what the export would, in words and not by an exception: <c>--shape</c> is white unless given.</summary>
    [Theory]
    [InlineData]
    [InlineData("--shape", "white")]
    [InlineData("--shape", "warped", "--channel-noise-correlation")]
    [InlineData("--shape", "warped", "--channel-noise-structure")]
    public async Task TheCommandLineRefusesTheSensorsGrainWithoutTheWarpedShape(params string[] more)
    {
        var said = new List<string>();
        var host = Substitute.For<IConsoleHost>();
        host.When(static h => h.WriteError(Arg.Any<string>())).Do(call => said.Add(call.Arg<string>()));
        string[] arguments = ["degrade", "--bake", "no-such-bake", "--out", "no-such-out", "--plates", "no-such-plates", "--mode", "stars", "--grain-from-sensor", .. more];
        var exit = await new DatasetSubCommand(host).Build().Parse(arguments).InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);
        exit.ShouldBe(1);
        said.ShouldHaveSingleItem().ShouldContain("it needs --shape warped");
    }

    private static double NextPixel(float[] a) => (Likeness(a, a, 1, 0) + Likeness(a, a, 0, 1)) / 2.0;

    /// <summary>
    /// How alike <paramref name="a"/> a step (<paramref name="dx"/>, <paramref name="dy"/>) on is to <paramref name="b"/>, read as the
    /// masters were: in squares of 16 px, each colour less its own best plane there and over its own scatter, the median of the squares.
    /// A photo's sky slopes and only squares of it are empty, so it can be read no other way; and a plane taken off a square takes some
    /// of a smooth grain with it, so a whole field read at once gives higher numbers, not comparable with these.
    /// </summary>
    private static double Likeness(float[] a, float[] b, int dx, int dy)
    {
        var squares = new List<double>();
        for (var y0 = 0; y0 < Size; y0 += Square)
        {
            for (var x0 = 0; x0 < Size; x0 += Square)
            {
                var (p, q) = (LessItsPlane(a, x0, y0), LessItsPlane(b, x0, y0));
                var sum = 0.0;
                for (var y = 0; y < Square - dy; y++)
                {
                    for (var x = 0; x < Square - dx; x++)
                    {
                        sum += p[y + dy, x + dx] * q[y, x];
                    }
                }
                squares.Add(sum / ((Square - dx) * (Square - dy)));
            }
        }
        squares.Sort();
        return (squares[(squares.Count - 1) / 2] + squares[squares.Count / 2]) / 2.0;
    }

    /// <summary>One square less its least-squares plane, over its own standard deviation.</summary>
    private static double[,] LessItsPlane(float[] field, int x0, int y0)
    {
        const double Middle = (Square - 1) / 2.0;
        double mean = 0.0, alongX = 0.0, alongY = 0.0, spread = 0.0;
        for (var y = 0; y < Square; y++)
        {
            for (var x = 0; x < Square; x++)
            {
                double v = field[((y0 + y) * Size) + x0 + x];
                mean += v;
                alongX += v * (x - Middle);
                alongY += v * (y - Middle);
                spread += (x - Middle) * (x - Middle);
            }
        }
        mean /= Square * Square;
        var rest = new double[Square, Square];
        var power = 0.0;
        for (var y = 0; y < Square; y++)
        {
            for (var x = 0; x < Square; x++)
            {
                var v = field[((y0 + y) * Size) + x0 + x] - mean - (((alongX * (x - Middle)) + (alongY * (y - Middle))) / spread);
                rest[y, x] = v;
                power += v * v;
            }
        }
        var sigma = Math.Sqrt(power / (Square * Square));
        for (var y = 0; y < Square; y++)
        {
            for (var x = 0; x < Square; x++)
            {
                rest[y, x] /= sigma;
            }
        }
        return rest;
    }
}
