using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CommunityToolkit.HighPerformance;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Hydrogen and oxygen of a colour camera behind a filter for two lines: taken apart in the linear picture by what the camera's colours see of each other's
/// line, and made equally bright in the stretched one.
/// </summary>
public class LinesApartTests(ITestOutputHelper output) : IDisposable
{
    private const int Size = 720;
    private const float Sky = 0.02f;
    private const string TwoLines = "Optolong L-Ultimate 3nm";

    private static readonly ColourCalibration s_balance = new(0.7f, 1f, 0.9f, ColourCalibrationSource.Spcc, Applied: true) { White = ColourWhite.SunLikeStar };

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static ImageMeta Osc(ColourCalibration? balance, string filter = TwoLines) => new()
    {
        Instrument = "ZWO ASI533MC Pro",
        SensorType = SensorType.Color,
        Filter = Filter.FromName(filter),
        ColourCalibration = balance,
        TargetRA = double.NaN,
        TargetDec = double.NaN,
    };

    private static Image Picture(Func<int, int, (double R, double G, double B)> above, ImageMeta meta, (double R, double G, double B)? gains = null, float sky = Sky)
    {
        var planes = new[] { new float[Size, Size], new float[Size, Size], new float[Size, Size] };
        var (r, g, b) = gains ?? (1, 1, 1);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var light = above(x, y);
                (planes[0][y, x], planes[1][y, x], planes[2][y, x]) = ((float)(sky + (light.R / r)), (float)(sky + (light.G / g)), (float)(sky + (light.B / b)));
            }
        }

        return new Image(planes, BitDepth.Float32, 1f, 0f, 0f, meta).WithObservedRange();
    }

    // A round glow about a place, 1 there: how much of it is left at a pixel.
    private static double Glow(int x, int y, double atX, double atY, double wide) => Math.Exp(-(((x - atX) * (x - atX)) + ((y - atY) * (y - atY))) / (2 * wide * wide));

    private static async Task<LineLeak> LeakAsync(ImageMeta meta)
    {
        var (leak, why) = await LineLeak.OfAsync(meta, 3, TestContext.Current.CancellationToken);
        return leak.ShouldNotBeNull(why);
    }

    // A white star, pure hydrogen and pure oxygen as the camera sees them, each a square of its own on an even sky.
    private static Func<int, int, (double R, double G, double B)> Squares(LineLeak leak) => (x, y) => (x / 80, y / 80) switch
    {
        (2, 2) => (0.5, 0.5, 0.5),
        (4, 2) => (0.4, 0.4 * leak.InGreen, 0.4 * leak.InBlue),
        (6, 2) => (0.3 * leak.OxygenInRed, 0.3, 0.18),
        _ => (0, 0, 0),
    };

    private static (float R, float G, float B) At(Image image, int square) => (image[0, 200, (square * 80) + 40], image[1, 200, (square * 80) + 40], image[2, 200, (square * 80) + 40]);

    /// <summary>
    /// What green and blue see of hydrogen beside red, and red of oxygen beside green, through this filter: worked out from the same curves by another program. The
    /// brighter a colour's white is, the less of it one line's light is, so the shares go with the white.
    /// </summary>
    [Theory]
    [InlineData(ColourWhite.SunLikeStar, 0.132, 0.087, 0.056)]
    [InlineData(ColourWhite.AverageSpiralGalaxy, 0.172, 0.115, 0.043)]
    public async Task WhatTheColoursSeeOfEachOthersLineIsReadOffTheCurves(ColourWhite white, double inGreen, double inBlue, double inRed)
    {
        var leak = await LeakAsync(Osc(s_balance with { White = white }));

        output.WriteLine(leak.Words);
        leak.RedLine.ShouldBe(Bandpass.Ha);
        leak.InGreen.ShouldBe(inGreen, 0.004);
        leak.InBlue.ShouldBe(inBlue, 0.004);
        leak.OxygenInRed.ShouldBe(inRed, 0.003);
    }

    [Fact]
    public async Task EachColourKeepsItsOwnLineAndAWhiteStarStaysWhite()
    {
        var meta = Osc(s_balance);
        var leak = await LeakAsync(meta);

        var apart = Picture(Squares(leak), meta).WithLinesApart(leak);

        var star = At(apart, 2);
        star.R.ShouldBe(Sky + 0.5f, 1e-4f);
        star.G.ShouldBe(Sky + 0.5f, 1e-4f);
        star.B.ShouldBe(Sky + 0.5f, 1e-4f);
        var hydrogen = At(apart, 4);
        hydrogen.R.ShouldBeGreaterThan(Sky + 0.39f, "hydrogen stays in red");
        hydrogen.G.ShouldBe(Sky, 1e-4f, "and none of it is left in green");
        hydrogen.B.ShouldBe(Sky, 1e-4f, "nor in blue");
        var oxygen = At(apart, 6);
        oxygen.R.ShouldBe(Sky, 1e-4f, "no oxygen is left in red");
        oxygen.G.ShouldBeGreaterThan(Sky + 0.29f);
        oxygen.B.ShouldBeGreaterThan(Sky + 0.17f);
        apart[1, 700, 700].ShouldBe(Sky, 1e-5f, "the sky stays");
        apart.ImageMeta.LinesApart.ShouldBeTrue();
    }

    /// <summary>A master as the stacker writes it holds its balance in the header and not in the pixels: the same picture comes out, in its own units.</summary>
    [Fact]
    public async Task ABalanceThatIsNotInThePixelsYetIsReadOffTheHeader()
    {
        var gains = (R: 0.7, G: 1.0, B: 0.9);
        var (done, stated) = (Osc(s_balance), Osc(s_balance with { Applied = false }));
        var (leak, raw) = (await LeakAsync(done), await LeakAsync(stated));
        var expected = Picture(Squares(leak), done).WithLinesApart(leak);

        var apart = Picture(Squares(leak), stated, gains).WithLinesApart(raw);

        foreach (var square in new[] { 2, 4, 6, 8 })
        {
            var (want, have) = (At(expected, square), At(apart, square));
            ((have.R - Sky) * gains.R).ShouldBe(want.R - Sky, 1e-4);
            ((have.G - Sky) * gains.G).ShouldBe(want.G - Sky, 1e-4);
            ((have.B - Sky) * gains.B).ShouldBe(want.B - Sky, 1e-4);
        }
    }

    /// <summary>
    /// A nebula that shows half as much green beside its red as the curves say of pure hydrogen, as stacks with a wrong balance do (#2787): no more is taken out than
    /// is there, or green would have a hole where red is bright. Its blue holds more than the leak, and there the curves count.
    /// </summary>
    /// <remarks>Also where a small core is far brighter than the rest: its blocks differ so much among each other that the darkest of them once stood for the edge at their
    /// middle, and a fifth less was found than was there. And also where the balance stands in the header only: what the pixels show is in units of their own then.</remarks>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task NoMoreIsTakenOutThanThePictureShows(bool hasABrightCore, bool isBalanced)
    {
        var meta = Osc(s_balance with { Applied = isBalanced });
        var leak = await LeakAsync(meta);

        var nebula = HalfTheGreen(leak, meta, hasABrightCore, isBalanced ? (1, 1, 1) : (0.7, 1, 0.9));
        var held = leak.NoMoreThanIn(nebula);

        output.WriteLine($"by the curves {leak.Words}{Environment.NewLine}by the picture {held.Words}");
        held.InGreen.ShouldBe(0.5 * leak.InGreen, 0.03 * leak.InGreen);
        held.InBlue.ShouldBe(leak.InBlue);
        nebula.WithLinesApart(held)[1, 330, 360].ShouldBe(Sky, 0.003f, "no hole in green where hydrogen is brightest");
    }

    // A nebula of hydrogen with half as much green beside its red as the curves say, and more blue.
    private static Image HalfTheGreen(LineLeak leak, ImageMeta meta, bool hasABrightCore = false, (double R, double G, double B)? gains = null)
    {
        var rng = new Random(5);
        return Picture((x, y) =>
        {
            var red = hasABrightCore ? (0.1 * Glow(x, y, 360, 330, 150)) + (0.5 * Glow(x, y, 360, 330, 30)) : 0.3 * Glow(x, y, 360, 330, 150);
            return (red + Grain(rng), (0.5 * leak.InGreen * red) + Grain(rng), (1.6 * leak.InBlue * red) + Grain(rng));
        }, meta, gains);
    }

    private static double Grain(Random rng) => 0.0004 * ((rng.NextDouble() + rng.NextDouble() + rng.NextDouble()) - 1.5);

    /// <summary>A picture that shows nothing but grain says nothing of its colours: a slope read off grain is none at all, and nothing would be taken out of what is too faint to see.</summary>
    [Fact]
    public async Task WhereThereIsNothingButGrainTheCurvesCount()
    {
        var meta = Osc(s_balance);
        var leak = await LeakAsync(meta);
        var rng = new Random(6);

        leak.NoMoreThanIn(Picture((_, _) => (Grain(rng), Grain(rng), Grain(rng)), meta)).ShouldBe(leak);
    }

    [Theory]
    [InlineData(TwoLines, null, 3, "states no white balance")]
    [InlineData(TwoLines, ColourCalibrationSource.SkyBackground, 3, "states no white balance")]
    [InlineData("Optolong L-Quad Enhance", ColourCalibrationSource.Spcc, 3, "lets more through than emission lines")]
    [InlineData("Chroma R", ColourCalibrationSource.Spcc, 3, "does not pass both a red line and oxygen")]
    [InlineData("Ha", ColourCalibrationSource.Spcc, 3, "names no filter whose curve is known")]
    [InlineData("", ColourCalibrationSource.Spcc, 3, "names no filter whose curve is known")]
    [InlineData(TwoLines, ColourCalibrationSource.Spcc, 1, "not colour")]
    public async Task WhatIsMissingIsSaid(string filter, ColourCalibrationSource? source, int channels, string expected)
    {
        var meta = Osc(source is { } from ? s_balance with { Source = from } : null, filter);

        var (leak, why) = await LineLeak.OfAsync(meta, channels, TestContext.Current.CancellationToken);

        leak.ShouldBeNull();
        why.ShouldContain(expected);
        (await LineLeak.OfAsync(Osc(s_balance) with { SensorType = SensorType.Monochrome }, 3, TestContext.Current.CancellationToken)).Why.ShouldContain("how its camera sees colour");
    }

    private async Task<(OperationOutcome Outcome, string Result, List<string> Said)> RunAsync<T>(Operation<T> operation, T settings, string input) where T : class, new()
    {
        operation.Refusal(settings).ShouldBeNull();
        var said = new List<string>();
        var to = Path.Combine(_folders.Create("lines-out-").FullName, "result.fits");
        var outcome = await operation.RunAsync(settings, [OperationInput.FromFile(input)], to, said.Add, TestContext.Current.CancellationToken);
        said.ForEach(output.WriteLine);
        return (outcome, to, said);
    }

    private string Write(Image image)
    {
        var path = Path.Combine(_folders.Create("lines-").FullName, "m.fits");
        image.WriteToFitsFile(path);
        return path;
    }

    [Fact]
    public async Task TheStepWritesThePictureSaysWhatItTookAndDoesItOnce()
    {
        var meta = Osc(s_balance);
        var leak = await LeakAsync(meta);

        var (outcome, result, said) = await RunAsync(new SeparateLinesOperation(), new SeparateLinesSettings(), Write(Picture(Squares(leak), meta)));

        outcome.ShouldBe(OperationOutcome.Done);
        said.ShouldContain(static line => line.Contains("hydrogen taken out of green (13"));
        Image.TryReadFitsFile(result, out var apart).ShouldBeTrue();
        At(apart.ShouldNotBeNull(), 4).G.ShouldBe(Sky, 1e-4f);
        apart.ImageMeta.LinesApart.ShouldBeTrue("the file says so");
        apart.ImageMeta.ColourCalibration.ShouldNotBeNull().White.ShouldBe(ColourWhite.SunLikeStar);

        var (again, _, _) = await RunAsync(new SeparateLinesOperation(), new SeparateLinesSettings(), result);
        again.Message.ShouldContain("apart already");
    }

    /// <summary>What is wrong with a picture is said: a raw mosaic is refused, and one that shows less than the curves say, or that was stretched before, is worked on and told of.</summary>
    [Fact]
    public async Task TheStepSaysWhatIsNotAsItShouldBe()
    {
        var meta = Osc(s_balance);
        var leak = await LeakAsync(meta);

        var mosaic = new Image([new float[64, 64]], BitDepth.Float32, 1f, 0f, 0f, meta with { SensorType = SensorType.RGGB, ColourCalibration = null });
        (await RunAsync(new SeparateLinesOperation(), new SeparateLinesSettings(), Write(mosaic))).Outcome.Message.ShouldContain("debayer it first");

        var (_, _, asItShouldBe) = await RunAsync(new SeparateLinesOperation(), new SeparateLinesSettings(), Write(Picture(Squares(leak), meta)));
        asItShouldBe.ShouldNotContain(static line => line.Contains("not quite right") || line.Contains("looks stretched"));

        var (_, _, less) = await RunAsync(new SeparateLinesOperation(), new SeparateLinesSettings(), Write(HalfTheGreen(leak, meta)));
        less.ShouldContain(static line => line.Contains("its white balance is not quite right"));

        var (_, _, stretched) = await RunAsync(new SeparateLinesOperation(), new SeparateLinesSettings(), Write(Stretched(oxygen: 0.15, meta)));
        stretched.ShouldContain(static line => line.Contains("looks stretched"));
    }

    /// <summary>Where it is not known what the colours see of each other's line the step stops, or writes the picture as it is where that is asked for.</summary>
    [Fact]
    public async Task APictureWhoseLinesCannotBeToldApartGoesOnOnlyWhereThatIsAskedFor()
    {
        var master = Picture(Squares(await LeakAsync(Osc(s_balance))), Osc(null));
        for (var c = 0; c < 3; c++)
        {
            master.GetChannelArray(c).AsSpan2D()[.., ..24].Clear();
        }
        var input = Write(master);

        var (stopped, _, _) = await RunAsync(new SeparateLinesOperation(), new SeparateLinesSettings(), input);
        var (went, result, said) = await RunAsync(new SeparateLinesOperation(), new SeparateLinesSettings { Optional = true }, input);

        stopped.Message.ShouldContain("no white balance measured from its stars");
        stopped.Message.ShouldContain("switch \"Go on with them mixed\" on (--optional)");
        went.ShouldBe(OperationOutcome.Done);
        said.ShouldContain(static line => line.Contains("goes on with its lines mixed: it states no white balance"));
        Image.TryReadFitsFile(result, out var written).ShouldBeTrue();
        var picture = written.ShouldNotBeNull();
        picture.ImageMeta.LinesApart.ShouldBeFalse();
        var border = picture.AbsentPixels().ShouldNotBeNull("a border without data, as the step leaves it that takes the lines apart");
        (border[300, 0], border[300, 23], border[300, 24]).ShouldBe((true, true, false));
        for (var c = 0; c < 3; c++)
        {
            for (var y = 0; y < Size; y++)
            {
                picture.GetChannelSpan(c).Slice((y * Size) + 24, Size - 24).SequenceEqual(master.GetChannelSpan(c).Slice((y * Size) + 24, Size - 24)).ShouldBeTrue($"colour {c} as it was, row {y}");
            }
        }
    }

    /// <summary>A master is exactly zero where no frame reached, and every step after this one knows its border by that. A share of the skies stood there once.</summary>
    [Fact]
    public async Task WhereNoFrameReachedThereIsStillNothing()
    {
        var meta = Osc(s_balance with { Applied = false });
        var master = Picture(Squares(await LeakAsync(meta)), meta, (0.7, 1, 0.9));
        for (var c = 0; c < 3; c++)
        {
            master.GetChannelArray(c).AsSpan2D()[.., ..24].Clear();
        }

        var (_, result, _) = await RunAsync(new SeparateLinesOperation(), new SeparateLinesSettings(), Write(master));

        Image.TryReadFitsFile(result, out var apart).ShouldBeTrue();
        var border = apart.ShouldNotBeNull().AbsentPixels().ShouldNotBeNull("a border without data");
        (border[300, 0], border[300, 23], border[300, 24]).ShouldBe((true, true, false));
    }

    // A stretched picture: a grainy sky, a nebula of hydrogen, one of oxygen that lies half over it, white stars, and a white square.
    private static Image Stretched(double oxygen, ImageMeta meta, int stars = 0, double? inBlue = null)
    {
        var rng = new Random(9);
        var starlight = new double[Size, Size];
        for (var i = 0; i < stars; i++)
        {
            var (atX, atY, light) = (10 + (rng.NextDouble() * (Size - 20)), 10 + (rng.NextDouble() * (Size - 20)), 0.05 + (rng.NextDouble() * 0.75));
            for (var y = (int)atY - 8; y <= (int)atY + 8; y++)
            {
                for (var x = (int)atX - 8; x <= (int)atX + 8; x++)
                {
                    if (x is >= 0 and < Size && y is >= 0 and < Size)
                    {
                        starlight[y, x] += light * Glow(x, y, atX, atY, 1.9);
                    }
                }
            }
        }

        return Picture((x, y) =>
        {
            if (x is >= 600 and < 640 && y is >= 600 and < 640)
            {
                return (0.8, 0.8, 0.8);
            }

            var (h, o, s) = (0.45 * Glow(x, y, 300, 300, 130), oxygen * Glow(x, y, 420, 380, 130), starlight[y, x]);
            var b = inBlue is { } blue ? blue * Glow(x, y, 420, 380, 130) : o;
            return (Math.Min(h + s + Grain(), 0.8), Math.Min(o + s + Grain(), 0.8), Math.Min(b + s + Grain(), 0.8));
        }, meta, sky: 0.2f);

        double Grain() => 0.02 * Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
    }

    private static double Mean(Image image, int channel, int atX, int atY, int side = 24)
    {
        var sum = 0.0;
        for (var y = atY - (side / 2); y < atY + (side / 2); y++)
        {
            for (var x = atX - (side / 2); x < atX + (side / 2); x++)
            {
                sum += image[channel, y, x];
            }
        }
        return sum / (side * side);
    }

    /// <summary>
    /// Weak oxygen comes up towards hydrogen, by as much as is asked for; hydrogen, the sky and white stay where they are. The levels are what the same rule, written a
    /// second time in another language, gives for such a picture.
    /// </summary>
    [Fact]
    public void WeakOxygenIsMadeAsBrightAsHydrogen()
    {
        var picture = Stretched(oxygen: 0.15, Osc(s_balance));
        picture.GetChannelArray(1)[610, 610] = 1.5f;

        var whole = picture.WithLinesEquallyBright(ColourChannel.Red, 1, oneOxygen: true, out var lifts);
        var half = picture.WithLinesEquallyBright(ColourChannel.Red, 0.5, oneOxygen: true, out _);

        var (before, after, between) = (Mean(picture, 1, 420, 380), Mean(whole, 1, 420, 380), Mean(half, 1, 420, 380));
        output.WriteLine($"oxygen at its brightest {before:F3}, half {between:F3}, whole {after:F3}; hydrogen {Mean(picture, 0, 300, 300):F3}; lifts {string.Join(", ", lifts)}");
        before.ShouldBe(0.349, 0.01);
        between.ShouldBe(0.457, 0.015);
        after.ShouldBe(0.543, 0.015, "its light as bright as hydrogen's on average; at its brightest that is 0.65");
        Mean(whole, 1, 60, 660).ShouldBe(Mean(picture, 1, 60, 660), 0.007, "the sky moves by less than half its grain");
        whole[1, 620, 620].ShouldBe(1f, 1e-6f, "white stays white");
        whole[1, 610, 610].ShouldBe(1.5f, "and what stands above it, as a deblurred star does");
        whole.GetChannelSpan(0).SequenceEqual(picture.GetChannelSpan(0)).ShouldBeTrue("hydrogen is the yardstick");
        lifts.Length.ShouldBe(2);
        lifts[0].Lift.ShouldBe(lifts[1].Lift, 1e-9, "green and blue hold one line and get one curve");
    }

    /// <summary>
    /// How far a line is lifted is told by the nebula, so the same one comes out the same in a rich field and in a poor one, where a mean over all pixels takes the stars'
    /// light, which is equal in every colour, for the lines' own.
    /// </summary>
    [Theory]
    [InlineData(0.3, 1.61)]
    [InlineData(0.15, 3.36)]
    public void StarsDoNotChangeHowFarALineIsLifted(double oxygen, double expected)
    {
        _ = Stretched(oxygen, Osc(s_balance)).WithLinesEquallyBright(ColourChannel.Red, 1, oneOxygen: true, out var poor);
        _ = Stretched(oxygen, Osc(s_balance), stars: 400).WithLinesEquallyBright(ColourChannel.Red, 1, oneOxygen: true, out var rich);

        output.WriteLine($"lifted {poor[0].Lift:F3} times without stars, {rich[0].Lift:F3} times among 400");
        poor[0].Lift.ShouldBe(expected, 0.05 * expected);
        rich[0].Lift.ShouldBe(poor[0].Lift, 0.03 * expected);
    }

    /// <summary>Where there is no oxygen, or less than a tenth of hydrogen's light, lifting it would show the noise and what the stars leave, and nothing else.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(0.03)]
    public void ALineThatIsNotThereIsLeftAlone(double oxygen)
    {
        var picture = Stretched(oxygen, Osc(s_balance), stars: 400);

        var same = picture.WithLinesEquallyBright(ColourChannel.Red, 1, oneOxygen: true, out var lifts);

        lifts.ShouldAllBe(static lift => lift.Lift == 1);
        same.GetChannelSpan(1).SequenceEqual(picture.GetChannelSpan(1)).ShouldBeTrue();
    }

    /// <summary>Three mono masters made into one picture have hydrogen in green: it stays as it is there, and red and blue, a line of their own each, are lifted each by its own.</summary>
    [Fact]
    public void HydrogenMayLieInGreen()
    {
        var (h, o) = (Stretched(oxygen: 0.15, Osc(s_balance)), Stretched(oxygen: 0.3, Osc(s_balance)));
        var sho = new Image([h.GetChannelArray(1), h.GetChannelArray(0), o.GetChannelArray(1)], BitDepth.Float32, 1f, 0f, 0f, h.ImageMeta).WithObservedRange();

        var level = sho.WithLinesEquallyBright(ColourChannel.Green, 1, oneOxygen: false, out var lifts);

        level.GetChannelSpan(1).SequenceEqual(sho.GetChannelSpan(1)).ShouldBeTrue("hydrogen is the yardstick");
        lifts.Select(static lift => lift.Colour).ShouldBe([ColourChannel.Red, ColourChannel.Blue]);
        (lifts[0].Lift, lifts[1].Lift).ShouldSatisfyAllConditions(
            it => it.Item1.ShouldBe(3.36, 0.17, "sulphur, the weaker one"),
            it => it.Item2.ShouldBe(1.61, 0.08, "oxygen"));
    }

    /// <summary>
    /// How far a line is lifted is read where the picture has data, and not at its edge: exact zeros, where no frame reached, say as little as pixels that are missing, and
    /// the outer tenth, where few frames lie, may hold any light at all.
    /// </summary>
    [Fact]
    public void NeitherAnEmptyBorderNorTheEdgeSaysHowFarALineIsLifted()
    {
        float Lift(float border, float atTheEdge)
        {
            var picture = Stretched(oxygen: 0.15, Osc(s_balance));
            for (var c = 0; c < 3; c++)
            {
                picture.GetChannelArray(c).AsSpan2D()[500.., ..].Fill(border);
            }
            picture.GetChannelArray(0).AsSpan2D()[..70, ..].Fill(atTheEdge);
            _ = picture.WithLinesEquallyBright(ColourChannel.Red, 1, oneOxygen: true, out var lifts);
            return (float)lifts[0].Lift;
        }

        var expected = Lift(border: float.NaN, atTheEdge: 0.2f);
        output.WriteLine($"lifted {expected:F3} times");

        expected.ShouldBeGreaterThan(1.5f);
        Lift(border: 0f, atTheEdge: 0.2f).ShouldBe(expected);
        Lift(border: float.NaN, atTheEdge: 0.9f).ShouldBe(expected);
    }

    [Fact]
    public void AVeryWeakLineIsLiftedOnlySoFar()
    {
        var picture = Stretched(oxygen: 0.06, Osc(s_balance));

        _ = picture.WithLinesEquallyBright(ColourChannel.Red, 1, oneOxygen: true, out var lifts);

        lifts.ShouldAllBe(static lift => lift.Held && Math.Abs(lift.Lift - Image.MostLift) < 1e-9);
    }

    /// <summary>
    /// Behind a filter for two lines green and blue hold one oxygen and get one curve, also where the file has no <c>LINESEP</c> and the filter is a
    /// product's name, which states no bandpass. Behind anything else each gets a curve of its own.
    /// </summary>
    [Theory]
    [InlineData(TwoLines, true)]
    [InlineData("Optolong L-Quad Enhance", false)]
    [InlineData("", false)]
    public async Task GreenAndBlueGetOneCurveBehindAFilterForTwoLines(string filter, bool oneCurve)
    {
        var picture = Stretched(oxygen: 0.3, Osc(s_balance, filter), inBlue: 0.15);

        var (_, _, said) = await RunAsync(new NormalizeLinesOperation(), new NormalizeLinesSettings(), Write(picture));

        var lifts = said.Select(static line => Regex.Match(line, @"green lifted ([\d.]+) times.*blue lifted ([\d.]+) times")).Single(static match => match.Success);
        (lifts.Groups[1].Value == lifts.Groups[2].Value).ShouldBe(oneCurve, lifts.Value);
    }

    /// <summary>A filter whose own curve is not in the data cannot be told to pass two lines, and the step says that it does not know it.</summary>
    [Theory]
    [InlineData("Optolong L-eXtreme", true)]
    [InlineData("Antlia ALP-T", true)]
    [InlineData(TwoLines, false)]
    [InlineData("", false)]
    [InlineData("Unknown", false)]
    public async Task AFilterWhoseCurveIsNotKnownIsSaid(string filter, bool said)
    {
        var picture = Stretched(oxygen: 0.3, Osc(s_balance, filter), inBlue: 0.15);

        var (_, _, lines) = await RunAsync(new NormalizeLinesOperation(), new NormalizeLinesSettings(), Write(picture));

        // A silent row looks for the remark under any name: a picture with no filter reads back as "Unknown".
        var remark = said ? $"its filter ({filter}) is not one whose curve is known here" : "is not one whose curve is known here";
        lines.Any(line => line.Contains(remark)).ShouldBe(said);
    }

    [Fact]
    public async Task ALineBrighterThanHydrogenIsBroughtDownAndSaidSo()
    {
        var picture = Stretched(oxygen: 0.6, Osc(s_balance));

        var level = picture.WithLinesEquallyBright(ColourChannel.Red, 1, oneOxygen: true, out var lifts);
        var (_, _, said) = await RunAsync(new NormalizeLinesOperation(), new NormalizeLinesSettings(), Write(picture));

        lifts.ShouldAllBe(static lift => lift.Lift < 1 && !lift.Held);
        Mean(level, 1, 420, 380).ShouldBeLessThan(Mean(picture, 1, 420, 380) - 0.05);
        said.ShouldContain(static line => line.Contains("green brought down to 0.") && line.Contains("blue brought down to 0."));
    }

    [Fact]
    public async Task TheStepOfEqualLinesSaysWhatItDidAndWhatShouldHaveComeBefore()
    {
        var (outcome, result, said) = await RunAsync(new NormalizeLinesOperation(), new NormalizeLinesSettings(), Write(Stretched(oxygen: 0.15, Osc(s_balance))));

        outcome.ShouldBe(OperationOutcome.Done);
        said.ShouldContain(static line => line.Contains("green lifted") && line.Contains("blue lifted"));
        said.ShouldContain(static line => line.Contains("image separate-lines"), "its green still holds hydrogen");
        File.Exists(result).ShouldBeTrue();

        var (_, _, apart) = await RunAsync(new NormalizeLinesOperation(), new NormalizeLinesSettings(), Write(Stretched(oxygen: 0.15, Osc(s_balance) with { LinesApart = true })));
        apart.ShouldNotContain(static line => line.Contains("image separate-lines"));
        new NormalizeLinesOperation().Refusal(new NormalizeLinesSettings { Strength = 0 }).ShouldNotBeNull();
        new NormalizeLinesOperation().Refusal(new NormalizeLinesSettings { Strength = double.NaN }).ShouldNotBeNull();
    }
}
