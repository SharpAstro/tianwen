using Shouldly;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval.Scoring;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The bright-star dig read (<see cref="BrightStarDig"/>, <c>tianwen dataset starless-check dig</c>). Its float32 arithmetic
/// is pinned to values numpy 2.5.2 and scipy 1.18.0 printed, as bit patterns, on the inputs <see cref="StarlessCheckTests"/>
/// uses cast to float32; the read itself on frames built here with known answers. Parity with <c>dig_read.py</c> on the
/// held-out masters is the PR's table, not a test: the masters are not in the repo.
/// </summary>
[Collection("Imaging")]
public class BrightStarDigTests
{
    private const int Size = 400;
    private const float Sky = 0.1f;
    private const float PlaneSigma = 0.001f;

    private static float[] Values(int n)
    {
        var values = new float[n];
        for (var i = 0; i < n; i++)
        {
            values[i] = (float)(((((long)i * 7919) % 2003) - 1001) / 3.0 * Math.Pow(2.0, (i % 13) - 6));
        }
        return values;
    }

    [Theory]
    [InlineData(1, -1062808235)]
    [InlineData(5, 1120912043)]
    [InlineData(8, 1141889109)]
    [InlineData(9, 1147525205)]
    [InlineData(113, -973395371)]
    [InlineData(128, -983382800)]
    [InlineData(129, -968063346)]
    [InlineData(317, -979757816)]
    [InlineData(1000, -958206310)]
    [InlineData(16384, 1177496352)]
    public void AFloat32SumIsNumpysPairwiseSumToTheBit(int n, int numpyBits)
    {
        BitConverter.SingleToInt32Bits(NumpyParity.Sum((ReadOnlySpan<float>)Values(n))).ShouldBe(numpyBits);
    }

    [Theory]
    [InlineData(4, 1096007680)]
    [InlineData(113, 1062382251)]
    [InlineData(1000, 1040187392)]
    public void AFloat32MedianIsNumpysToTheBit(int n, int numpyBits)
    {
        BitConverter.SingleToInt32Bits(NumpyParity.MedianInPlace(Values(n))).ShouldBe(numpyBits);
    }

    [Theory]
    [InlineData(0, 0, 1156762055, 1180871339)]
    [InlineData(0, 22, 1147744103, 1159714133)]
    [InlineData(8, 11, 1164937690, 1185185792)]
    [InlineData(16, 3, 1153996118, 1184399360)]
    [InlineData(16, 22, 1166178674, 1184006144)]
    public void TheFloat32FiltersAreScipysUniformAndMaximumFiltersMirroredAtTheBorder(int y, int x, int uniformBits, int maximumBits)
    {
        const int width = 23, height = 17;
        var plane = Values(width * height);
        var uniform = NumpyParity.UniformFilter(plane, width, height, 3);
        var maximum = NumpyParity.MaximumFilter(plane, width, height, 5);
        BitConverter.SingleToInt32Bits(uniform[(y * width) + x]).ShouldBe(uniformBits);
        BitConverter.SingleToInt32Bits(maximum[(y * width) + x]).ShouldBe(maximumBits);
        // Every pixel, through numpy's float32 sum of each whole output.
        BitConverter.SingleToInt32Bits(NumpyParity.Sum((ReadOnlySpan<float>)uniform)).ShouldBe(1178420056);
        BitConverter.SingleToInt32Bits(NumpyParity.Sum((ReadOnlySpan<float>)maximum)).ShouldBe(1246745797);
    }

    [Fact]
    public void TheEightyOnePixelMaximumIsScipysOnEveryPixel()
    {
        const int width = 200, height = 150;
        var maximum = NumpyParity.MaximumFilter(Values(width * height), width, height, 81);
        BitConverter.SingleToInt32Bits(NumpyParity.Sum((ReadOnlySpan<float>)maximum)).ShouldBe(1310206540);
    }

    [Theory]
    [InlineData(4.93e-05, "4.93e-05")]
    [InlineData(-0.0, "-0.00e+00")]
    [InlineData(123456.0, "1.23e+05")]
    [InlineData(9.995e-5, "1.00e-04")]
    public void ScientificFormatsAsPythonDoes(double value, string python)
    {
        PythonFormat.Scientific(value, 2).ShouldBe(python);
    }

    [Fact]
    public void ABrightIsolatedStarOnSmoothSkyIsFoundOnceAndOneNearTheEdgeIsNot()
    {
        var planes = SkyPlanes(seed: 1);
        AddStar(planes, 200, 210, peak: 1.0);
        AddStar(planes, 120, 300, peak: 1.0);
        var found = BrightStarDig.Find(AsImage(planes));
        found.Stars.Length.ShouldBe(1);
        var star = found.Stars[0];
        (star.X, star.Y).ShouldBe((200, 210));
        star.Ground.ShouldBe(DigGround.Smooth);
        star.PeakSigma.ShouldBeGreaterThan(BrightStarDig.BrightSigma);
        // Grey light: blue and red alike.
        star.Colour.ShouldBe(0.0, 0.01);
    }

    [Fact]
    public void AStarWithABrightNeighbourInItsRingIsLeftOutAndSoIsTheNeighbour()
    {
        var planes = SkyPlanes(seed: 2);
        AddStar(planes, 200, 200, peak: 1.0);
        AddStar(planes, 230, 200, peak: 0.6);
        BrightStarDig.Find(AsImage(planes)).Stars.ShouldBeEmpty();
    }

    [Fact]
    public void ARingOnAGradientIsGradientGroundAndASteepOneIsLeftOut()
    {
        var flat = SkyPlanes(seed: 3);
        AddStar(flat, 200, 200, peak: 1.0);
        var noise = BrightStarDig.Find(AsImage(flat)).Noise;
        // Across the ring the left and right quadrant medians sit 44 px apart in x, so a slope of k noise / 44 a pixel spreads them k noise.
        var gentle = SkyPlanes(seed: 3, slope: 20 * noise / 44);
        AddStar(gentle, 200, 200, peak: 1.0);
        BrightStarDig.Find(AsImage(gentle)).Stars.Single().Ground.ShouldBe(DigGround.Gradient);
        var steep = SkyPlanes(seed: 3, slope: 200 * noise / 44);
        AddStar(steep, 200, 200, peak: 1.0);
        BrightStarDig.Find(AsImage(steep)).Stars.ShouldBeEmpty();
    }

    [Fact]
    public void APlateOfSkyReadsLevelAndAHoleReadsItsDepthInTheRingsSigma()
    {
        var level = BrightStarDig.DigAt(AsImage(SkyPlanes(seed: 4)), 200, 200);
        level.R.ShouldBe(0.0, 0.3);
        level.Grey.ShouldBe(0.0, 0.3);
        var dug = SkyPlanes(seed: 4);
        Dig(dug, 200, 200, 2 * PlaneSigma);
        var hole = BrightStarDig.DigAt(AsImage(dug), 200, 200);
        // Two plane sigmas in each plane; the grey mean of three planes has a sigma of 1 / sqrt 3 of theirs.
        hole.R.ShouldBe(-2.0, 0.3);
        hole.G.ShouldBe(-2.0, 0.3);
        hole.B.ShouldBe(-2.0, 0.3);
        hole.Grey.ShouldBe(-2.0 * Math.Sqrt(3), 0.35);
    }

    [Fact]
    public void ATiltUnderAHoleIsTakenByTheRingsPlaneSoTheHoleStillReadsItsDepth()
    {
        // 0.0005 a pixel is half a plane sigma: across the ring it would spread the ring by forty sigmas without the plane.
        var tilted = SkyPlanes(seed: 5, slope: 0.0005f, slopeY: -0.0003f);
        Dig(tilted, 200, 200, 2 * PlaneSigma);
        BrightStarDig.DigAt(AsImage(tilted), 200, 200).R.ShouldBe(-2.0, 0.3);
    }

    [Fact]
    public void ASetIsReadPerArmWithTheBrightestTenthAWatchedStarAndTheScriptsRows()
    {
        using var temp = new TempFolders();
        var folder = temp.Create("digset").FullName;
        var master = SkyPlanes(seed: 6);
        AddStar(master, 200, 200, peak: 1.0);
        AsImage(master).WriteToFitsFile(Path.Combine(folder, "master.fits"));
        AsImage(SkyPlanes(seed: 7)).WriteToFitsFile(Path.Combine(folder, "level.fits"));
        var dug = SkyPlanes(seed: 7);
        Dig(dug, 200, 200, 2 * PlaneSigma);
        AsImage(dug).WriteToFitsFile(Path.Combine(folder, "dug.fits"));
        var setPath = Path.Combine(folder, "set.json");
        File.WriteAllText(setPath, """
            {"masters":[{"name":"field","path":"master.fits"}],
             "arms":[{"label":"level","plates":{"field":"level.fits"}},{"label":"dug","plates":{"field":"dug.fits"}}],
             "watch":[{"name":"the star","master":"field","x":200,"y":200}]}
            """);

        var read = BrightStarDig.Run(DigSet.Load(setPath));

        read.Lines[0].ShouldStartWith("field: 1 smooth, 0 on a gradient (sky noise ");
        read.Lines.ShouldContain("# smooth ground: per arm, the grey disc against the ring's plane, in the ring's sigma (a dig is negative)");
        // The script's columns: the label to 16, the count to 5, the median to 7, the 10th percentile to 9, the shares to 11 and 10.
        var levelRow = $"{"level",-16} {1,5}   +0.";
        var dugRow = $"{"dug",-16} {1,5}   -3.";
        read.Lines.ShouldContain(l => (l.StartsWith(levelRow) || l.StartsWith($"{"level",-16} {1,5}   -0.")) && l.EndsWith($"{"0",11}% {"0",10}%"));
        read.Lines.ShouldContain(l => l.StartsWith(dugRow) && l.EndsWith($"{"100",11}% {"100",10}%"));
        read.Lines.ShouldContain(l => l.StartsWith("# the brightest tenth of smooth-ground stars, peak ") && l.Contains("(1 stars)"));
        read.Lines.ShouldContain(l => l.StartsWith(dugRow) && l.EndsWith($"{"100.0",11}% {"100.0",10}%"));
        read.Lines.ShouldContain("## the star (field, x 200, y 200)");
        read.Watched[("the star", "dug")].Grey.ShouldBe(read.Rows["dug"].Single().Dig.Grey);

        using var json = new MemoryStream();
        BrightStarDig.WriteRows(read, json);
        using var doc = JsonDocument.Parse(json.ToArray());
        var row = doc.RootElement.GetProperty("dug")[0];
        row[0].GetString().ShouldBe("field");
        row[1].GetString().ShouldBe("smooth");
        (row[2].GetInt32(), row[3].GetInt32()).ShouldBe((200, 200));
        row[5][3].GetDouble().ShouldBe(read.Rows["dug"].Single().Dig.Grey);
    }

    [Fact]
    public void ADigSetWithARootsEntryIsReadAsWithoutIt()
    {
        // training/star-removal/dig-heldout-set.json carries a "roots" entry that starless_check_parity.py reads (#2778); the verb ignores it.
        using var temp = new TempFolders();
        var folder = temp.Create("digset").FullName;
        File.WriteAllText(Path.Combine(folder, "here.fits"), "x");
        var setPath = Path.Combine(folder, "set.json");
        File.WriteAllText(setPath, """
            {"roots":{"rounds":"D:/temp/tianwen-scratch"},
             "masters":[{"name":"a","path":"here.fits"}],
             "arms":[{"label":"x","plates":{"a":"here.fits"}}]}
            """);

        var set = DigSet.Load(setPath);

        set.Masters.Select(static m => m.Name).ShouldBe(["a"]);
        set.Arms.Select(static a => a.Label).ShouldBe(["x"]);
    }

    [Fact]
    public void ADigSetNamingMissingFilesOrAnUnlistedMasterIsRefusedNamingEach()
    {
        using var temp = new TempFolders();
        var folder = temp.Create("digset").FullName;
        File.WriteAllText(Path.Combine(folder, "here.fits"), "x");
        var setPath = Path.Combine(folder, "set.json");
        File.WriteAllText(setPath, """
            {"masters":[{"name":"a","path":"here.fits"}],
             "arms":[{"label":"x","plates":{"a":"gone.fits"}}]}
            """);
        var missing = Should.Throw<InvalidDataException>(() => DigSet.Load(setPath));
        missing.Message.ShouldContain("gone.fits");
        missing.Message.ShouldNotContain("here.fits;");
        File.WriteAllText(setPath, """
            {"masters":[{"name":"a","path":"here.fits"},{"name":"a","path":"here.fits"}],
             "arms":[{"label":"x","plates":{"b":"here.fits"}}],
             "watch":[{"name":"s","master":"c","x":1,"y":1},{"name":"s","master":"a","x":2,"y":2}]}
            """);
        var wrong = Should.Throw<InvalidDataException>(() => DigSet.Load(setPath)).Message;
        wrong.ShouldContain("master 'a' listed twice");
        wrong.ShouldContain("a plate of 'b', which is not a listed master");
        wrong.ShouldContain("watched star 's' needs a name and a listed master");
        wrong.ShouldContain("watched star 's' listed twice");
    }

    private static Image AsImage(float[][] planes)
    {
        var frames = new float[3][,];
        for (var c = 0; c < 3; c++)
        {
            frames[c] = new float[Size, Size];
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    frames[c][y, x] = planes[c][(y * Size) + x];
                }
            }
        }
        return new Image(frames, BitDepth.Float32, 1f, 0f, 0f, default);
    }

    // Three planes of sky with Gaussian noise of PlaneSigma, each its own draw, and an optional tilt.
    private static float[][] SkyPlanes(int seed, float slope = 0f, float slopeY = 0f)
    {
        var random = new Random(seed);
        var planes = new float[3][];
        for (var c = 0; c < 3; c++)
        {
            planes[c] = new float[Size * Size];
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    var gauss = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
                    planes[c][(y * Size) + x] = Sky + (slope * (x - (Size / 2))) + (slopeY * (y - (Size / 2))) + (float)(PlaneSigma * gauss);
                }
            }
        }
        return planes;
    }

    private static void AddStar(float[][] planes, int cx, int cy, double peak)
    {
        const double sigma = 1.7;
        foreach (var plane in planes)
        {
            for (var y = cy - 15; y <= cy + 15; y++)
            {
                for (var x = cx - 15; x <= cx + 15; x++)
                {
                    double dx = x - cx, dy = y - cy;
                    plane[(y * Size) + x] += (float)(peak * Math.Exp(-((dx * dx) + (dy * dy)) / (2 * sigma * sigma)));
                }
            }
        }
    }

    // Lowers every plane by depth on the disc the read measures (r <= 8 px).
    private static void Dig(float[][] planes, int cx, int cy, float depth)
    {
        foreach (var plane in planes)
        {
            for (var y = cy - BrightStarDig.DiscRadius; y <= cy + BrightStarDig.DiscRadius; y++)
            {
                for (var x = cx - BrightStarDig.DiscRadius; x <= cx + BrightStarDig.DiscRadius; x++)
                {
                    if (((x - cx) * (x - cx)) + ((y - cy) * (y - cy)) <= BrightStarDig.DiscRadius * BrightStarDig.DiscRadius)
                    {
                        plane[(y * Size) + x] -= depth;
                    }
                }
            }
        }
    }
}
