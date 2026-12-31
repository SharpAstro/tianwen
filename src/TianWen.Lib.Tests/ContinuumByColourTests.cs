using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The continuum of a colour picture comes out colour by colour, and that of a mono line out of the colour that holds it: drawn fields whose
/// stars have colours of their own, so the scale or the light of another colour leaves stars standing.
/// </summary>
public class ContinuumByColourTests(ITestOutputHelper output) : IDisposable
{
    private const int Size = 256;

    // What part of each broadband colour passes the line filter's window in it.
    private static readonly double[] s_scales = [0.08, 0.03, 0.05];

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    // A field in three colours: the stars' light in each, and a glow that only the line picture has.
    private static (float[][,] Stars, float[,] Glow) Field()
    {
        var rng = new Random(21);
        var stars = new float[3][,];
        for (var c = 0; c < 3; c++)
        {
            stars[c] = new float[Size, Size];
        }
        for (var s = 0; s < 110; s++)
        {
            var (x, y, flux) = (6 + (rng.NextDouble() * (Size - 12)), 6 + (rng.NextDouble() * (Size - 12)), 4000 + (rng.NextDouble() * 50000));
            // Red stars and blue ones: three times as much of one colour as of the other.
            var red = rng.NextDouble();
            double[] share = [0.5 + red, 1.0, 1.5 - red];
            for (var c = 0; c < 3; c++)
            {
                for (var py = Math.Max(0, (int)y - 9); py < Math.Min(Size, (int)y + 10); py++)
                {
                    for (var px = Math.Max(0, (int)x - 9); px < Math.Min(Size, (int)x + 10); px++)
                    {
                        stars[c][py, px] += (float)(flux * share[c] * Math.Exp(-(((px - x) * (px - x)) + ((py - y) * (py - y))) / (2 * 1.7 * 1.7)) / 18);
                    }
                }
            }
        }

        var glow = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                glow[y, x] = (float)(120 * Math.Exp(-(((x - 170) * (x - 170)) + ((y - 90) * (y - 90))) / (2.0 * 45 * 45)));
            }
        }
        return (stars, glow);
    }

    private static float[,] Plane(float[,] stars, double scale, float[,]? glow, double sky, int seed)
    {
        var rng = new Random(seed);
        var plane = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var noise = Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
                plane[y, x] = (float)(sky + (scale * stars[y, x]) + (glow?[y, x] ?? 0f) + (2 * noise));
            }
        }
        return plane;
    }

    private string Write(string name, float[][,] planes, string filter)
    {
        var path = Path.Combine(_folders.Create("continuum-").FullName, name);
        var meta = new ImageMeta { SensorType = planes.Length > 1 ? SensorType.Color : SensorType.Monochrome, Filter = Filter.FromName(filter), TargetRA = double.NaN, TargetDec = double.NaN };
        new Image(planes, BitDepth.Float32, 65535f, 0f, 0f, meta).WriteToFitsFile(path);
        return path;
    }

    private async Task<(OperationOutcome Outcome, Image? Pure, List<string> Said)> SubtractAsync(string line, string continuum)
    {
        var said = new List<string>();
        var to = Path.Combine(_folders.Create("pure-").FullName, "pure.fits");
        var outcome = await new ContinuumOperation().SubtractAsync(new ContinuumSettings(), OperationInput.FromFile(line), OperationInput.FromFile(continuum), to, said.Add,
            TestContext.Current.CancellationToken);
        said.ForEach(output.WriteLine);
        return (outcome, File.Exists(to) && Image.TryReadFitsFile(to, out var pure) ? pure : null, said);
    }

    // What is left of the stars, as a part of what the line picture held of them, over the pixels where they are bright.
    private static double StarsLeft(Image pure, int channel, float[,] stars, double scale, float[,] glow, double sky)
    {
        double left = 0, held = 0;
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                if (stars[y, x] > 600)
                {
                    left += pure[channel, y, x] - sky - glow[y, x];
                    held += scale * stars[y, x];
                }
            }
        }
        return left / held;
    }

    [Fact]
    public async Task AddLineRefusesAMonoLineWhoseColourIsNotKnown()
    {
        var (stars, glow) = Field();
        var line = Write("line.fits", [Plane(stars[0], s_scales[0], glow, 60, 1)], "Antlia ALP-T 5nm");
        var broadband = Write("broadband.fits", [Plane(stars[0], 1, null, 200, 4), Plane(stars[1], 1, null, 210, 5), Plane(stars[2], 1, null, 190, 6)], "Optolong L-Quad Enhance");
        var to = Path.Combine(_folders.Create("with-line-").FullName, "with.fits");

        var outcome = await new AddLineOperation().RunAsync(new AddLineSettings { Scale = 0.08 }, [OperationInput.FromFile(broadband), OperationInput.FromFile(line)], to,
            say: null, TestContext.Current.CancellationToken);

        outcome.Message.ShouldContain("Name the filter on the line master");
        File.Exists(to).ShouldBeFalse();
    }

    [Fact]
    public async Task EveryColourOfAColourPictureHasAScaleOfItsOwn()
    {
        var (stars, glow) = Field();
        var line = Write("line.fits", [Plane(stars[0], s_scales[0], glow, 60, 1), Plane(stars[1], s_scales[1], glow, 50, 2), Plane(stars[2], s_scales[2], glow, 40, 3)], "Optolong L-Ultimate 3nm");
        var continuum = Write("continuum.fits", [Plane(stars[0], 1, null, 200, 4), Plane(stars[1], 1, null, 210, 5), Plane(stars[2], 1, null, 190, 6)], "Optolong L-Quad Enhance");

        var (outcome, pure, said) = await SubtractAsync(line, continuum);

        outcome.ShouldBe(OperationOutcome.Done);
        var picture = pure.ShouldNotBeNull();
        double[] skies = [60, 50, 40];
        for (var c = 0; c < 3; c++)
        {
            var left = StarsLeft(picture, c, stars[c], s_scales[c], glow, skies[c]);
            output.WriteLine($"channel {c}: {left:P1} of the stars' light is left");
            Math.Abs(left).ShouldBeLessThan(0.08, $"channel {c}: its own scale takes its stars out");
        }
        said.ShouldContain(l => l.StartsWith("red: flattest residual k", StringComparison.Ordinal), "the scales are told by colour");
        said.ShouldContain(l => l.StartsWith("blue: flattest residual k", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Ha", 0)]
    [InlineData("SII", 0)]
    [InlineData("OIII", 1)]
    [InlineData("Hb", 2)]
    [InlineData("Ha 3nm", 0)]
    [InlineData("Antlia 3nm Ha", 0)]
    [InlineData("Ha3nm", 0)]
    [InlineData("Optolong H-Alpha 7nm", 0)]
    [InlineData("OIII 3nm", 1)]
    [InlineData("Antlia O III 3nm", 1)]
    [InlineData("Ha-3nm", 0)] // a hyphen parts words as a space does
    [InlineData("OIII-3nm", 1)]
    [InlineData("Antlia-3nm-Ha", 0)]
    public async Task AMonoLineIsReadAgainstTheColourThatHoldsIt(string filter, int held)
    {
        var (stars, glow) = Field();
        var line = Write("line.fits", [Plane(stars[held], s_scales[held], glow, 60, 1)], filter);
        var continuum = Write("continuum.fits", [Plane(stars[0], 1, null, 200, 4), Plane(stars[1], 1, null, 210, 5), Plane(stars[2], 1, null, 190, 6)], "Optolong L-Quad Enhance");

        var (outcome, pure, said) = await SubtractAsync(line, continuum);

        outcome.ShouldBe(OperationOutcome.Done);
        var left = StarsLeft(pure.ShouldNotBeNull(), 0, stars[held], s_scales[held], glow, 60);
        output.WriteLine($"{left:P1} of the stars' light is left");
        Math.Abs(left).ShouldBeLessThan(0.08);
        said.ShouldContain(l => l.StartsWith("flattest residual k", StringComparison.Ordinal), "a mono line's report names no colour");
    }

    [Theory]
    [InlineData("Unknown", "Unknown")]
    [InlineData("Antlia ALP-T 5nm", "Antlia ALP-T 5nm")]
    [InlineData("Askar Ha OIII 7nm", "Askar Ha OIII 7nm")] // two lines of two colours
    [InlineData("Ha+OIII", "H-Alpha + OIII")] // recognised, so its display name is what is said
    public async Task AMonoLineWithoutANamedLineAsksWhichColourToTake(string filter, string namedAs)
    {
        var (stars, glow) = Field();
        var line = Write("line.fits", [Plane(stars[0], s_scales[0], glow, 60, 1)], filter);
        var continuum = Write("continuum.fits", [Plane(stars[0], 1, null, 200, 4), Plane(stars[1], 1, null, 210, 5), Plane(stars[2], 1, null, 190, 6)], "Optolong L-Quad Enhance");

        var (outcome, pure, _) = await SubtractAsync(line, continuum);

        outcome.Failure.ShouldNotBe(OperationOutcome.Done.Failure);
        outcome.Message.ShouldContain("Name the filter on the line master");
        outcome.Message.ShouldContain($"('{namedAs}')", Case.Sensitive, "the filter as a person reads it");
        pure.ShouldBeNull("and nothing is written");
    }
}
