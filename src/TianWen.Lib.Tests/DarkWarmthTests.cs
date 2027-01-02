using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A light loses no more of its dark's warmth than it has. The Large Magellanic Cloud of 2021-12-11 was taken with a camera without a cooler at 15 to 17 degrees and its only dark at 26: the dark's warm photosites, an eighth
/// of all, stood at a third of that in the lights, and the rest was dug out of the sky.
/// </summary>
public sealed class DarkWarmthTests(ITestOutputHelper output)
{
    private const int Size = 400;
    private const float Offset = 1000f, Sky = 2000f, Noise = 40f, DarkNoise = 6f;

    /// <summary>Colder than its dark, warmer, with its hot photosites taken out already by the program that took it, and as warm.</summary>
    [Theory]
    [InlineData(0.28f)]
    [InlineData(1.6f)]
    [InlineData(0f)]
    [InlineData(1f)]
    public void ALightLosesAsMuchWarmthAsItHas(float part)
    {
        var warm = WarmPhotosites(0.13);
        var dark = Dark(warm);

        var asItIs = OffTheSky(new Calibrator(Dark: dark).Apply(Light(warm, _ => part)), warm);
        var asked = OffTheSky(new Calibrator(Dark: dark) { Warmth = DarkWarmth.Of(dark, isMosaic: true) }.Apply(Light(warm, _ => part), out _, out var said), warm);

        output.WriteLine($"a light with {part} of the warmth: its warm photosites stand {asItIs:0} off the sky with the whole dark subtracted, {asked:0} with as much as it says it has, {said:0.00}");
        said.ShouldBe(part, 0.03f);
        // What a stack of a hundred lights has left of a photosite's noise is a tenth.
        Math.Abs(asked).ShouldBeLessThan(0.1f * Noise);
        if (part != 1f)
        {
            Math.Abs(asItIs).ShouldBeGreaterThan(3f * Noise, "or this light shows nothing");
        }
    }

    /// <summary>
    /// The photosites that a light is asked for are read eight at a time where all of their neighbours count, and each says to the bit what it says by itself: beside a warm neighbour, at the picture's edge,
    /// next to one without a value, in a photosite that is full.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhatALightIsAskedForIsWhatEachPhotositeSaysByItself(bool isMosaic)
    {
        var warm = WarmPhotosites(0.13);
        var warmth = DarkWarmth.Of(Dark(warm), isMosaic).ShouldNotBeNull();
        var plane = Light(warm, _ => 0.4f).GetChannelArray(0);
        var random = new Random(4);
        for (var i = 0; i < 2000; i++)
        {
            plane[random.Next(Size), random.Next(Size)] = random.Next(4) switch { 0 => float.NaN, 1 => float.PositiveInfinity, 2 => float.NegativeInfinity, _ => 60_000f };
        }
        var asked = warmth.AskedOnes;
        asked.Count(static one => one.IsWhole).ShouldBeInRange(asked.Length / 4, asked.Length * 9 / 10, "both ways are taken");
        var classes = asked.Max(static one => one.Class) + 1;
        int[] ofClass = [.. Enumerable.Range(0, classes).Select(c => asked.Count(one => one.Class == c))];
        int[] first = [.. Enumerable.Range(0, classes).Select(c => ofClass[..c].Sum())];
        var (counts, has, inTheDark) = (new int[classes], new float[asked.Length], new float[asked.Length]);

        warmth.ReadOverNeighbours(plane, full: 50_000f, scale: 0.7f, first, counts, has, inTheDark);

        for (var c = 0; c < classes; c++)
        {
            (float Has, float InTheDark)[] expected = [.. asked.Where(one => one.Class == c && plane[one.At / Size, one.At % Size] < 50_000f)
                .Select(one => (Has: warmth.OverNeighbours(plane, one.At), 0.7f * one.Over)).Where(static each => float.IsFinite(each.Has))];
            counts[c].ShouldBe(expected.Length, $"class {c}");
            for (var i = 0; i < expected.Length; i++)
            {
                (has[first[c] + i], inTheDark[first[c] + i]).ShouldBe(expected[i], $"the {i}th of class {c}");
            }
        }
        Should.Throw<ArgumentException>(() => warmth.ReadOverNeighbours(new float[Size, Size - 2], 50_000f, 1f, first, counts, has, inTheDark), "a light of another size has other photosites");
    }

    /// <summary>A row is corrected eight photosites at a time, and every one of them gets to the bit what it gets by itself: the cool ones, the warm ones among them, those without a value.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(64)]
    [InlineData(1003)]
    public void ARowIsItsPhotositesOneByOne(int width)
    {
        var random = new Random(17);
        // Two classes that said nothing, one of them the warmest.
        ImmutableArray<float> parts = [0.12f, 0.3f, 0.45f, float.NaN, 0.5f, 0.55f, 0.6f, 0.7f, 0.65f, 0.8f, float.NaN];
        ImmutableArray<float> middles = [4f, 25f, 60f, 150f, 375f, 900f, 2300f, 5800f, 14_000f, 36_000f, 90_000f];
        var has = new DarkWarmth.Reading(parts, middles, Spread: 6f, Middle: 300f);
        var (own, off, over, to) = (new float[width], new float[width], new float[width], new float[width]);
        for (var x = 0; x < width; x++)
        {
            off[x] = 500f + (30f * random.NextSingle());
            own[x] = random.Next(40) == 0 ? float.NaN : 520f + (200f * random.NextSingle());
            over[x] = random.Next(12) switch { 0 => float.NaN, 1 => -MathF.Exp(random.NextSingle() * 6f), 2 or 3 => MathF.Exp(random.NextSingle() * 13f), 4 => middles[random.Next(11)], _ => 12f * (random.NextSingle() - 0.5f) };
        }
        // One without neighbours to be held against is subtracted whole.
        float[] expected = [.. Enumerable.Range(0, width).Select(x => Math.Max(0f, own[x] - off[x] + (float.IsFinite(over[x]) ? (1f - has.At(over[x])) * 0.8f * over[x] : 0f) + 3f))];

        DarkWarmth.SubtractRow(own, off, over, pedestal: 3f, has, scale: 0.8f, to);

        for (var x = 0; x < width; x++)
        {
            BitConverter.SingleToInt32Bits(to[x]).ShouldBe(BitConverter.SingleToInt32Bits(expected[x]), $"photosite {x}, {over[x]} over its neighbours: {to[x]} for {expected[x]}");
        }
    }

    /// <summary>The warmest photosites grow slowest with the temperature, so a colder light has more left of theirs: 0.12 of a little warmth and 0.33 of much that night.</summary>
    [Fact]
    public void AWarmerPhotositeMayHaveAnotherPart()
    {
        var warm = WarmPhotosites(0.13);
        var dark = Dark(warm);
        static float Part(float over) => Math.Clamp(0.12f + (0.055f * MathF.Log(over / 200f)), 0.05f, 0.4f);

        var calibrated = new Calibrator(Dark: dark) { Warmth = DarkWarmth.Of(dark, isMosaic: true) }.Apply(Light(warm, Part));

        foreach (var (from, to) in new[] { (300f, 600f), (600f, 1500f), (1500f, 4000f), (4000f, 12000f) })
        {
            var off = OffTheSky(calibrated, warm, from, to);
            output.WriteLine($"warm by {from} to {to}: {off:0.0} off the sky");
            Math.Abs(off).ShouldBeLessThan(0.25f * Noise);
        }
    }

    /// <summary>For another exposure the dark's warmth is multiplied first, and the light then asked for what is left to say: here two thirds of twice as much.</summary>
    [Fact]
    public void ADarkOfAnotherExposureIsAskedForTheRest()
    {
        var warm = WarmPhotosites(0.13);
        var (dark, bias) = (Dark(warm), ImageOf((_, _) => Offset));

        var calibrator = new Calibrator(Dark: dark, DarkScale: 2f, DarkBias: bias) { Warmth = DarkWarmth.Of(dark, isMosaic: true) };
        var off = OffTheSky(calibrator.Apply(Light(warm, static _ => 4f / 3f), out _, out var said), warm);

        said.ShouldBe(2f / 3f, 0.03f);
        Math.Abs(off).ShouldBeLessThan(0.15f * Noise);
    }

    /// <summary>
    /// A master of few darks brings its own noise into every light at the same photosites, where no stack takes it out. A light has none of it, says so, and does not get it: only what the dark's photosites have in common with
    /// the light's is subtracted.
    /// </summary>
    [Fact]
    public void TheDarksOwnNoiseStaysOutOfTheLight()
    {
        var warm = WarmPhotosites(0.13);
        var dark = Dark(warm, noise: Noise);

        var plain = Grain(new Calibrator(Dark: dark).Apply(Light(warm, static _ => 0.3f)), warm);
        var asked = Grain(new Calibrator(Dark: dark) { Warmth = DarkWarmth.Of(dark, isMosaic: true) }.Apply(Light(warm, static _ => 0.3f)), warm);

        output.WriteLine($"a light with a grain of {Noise} has {plain:0.0} with the dark subtracted as it is, {asked:0.0} with as much of it as it has");
        plain.ShouldBeGreaterThan(1.3f * Noise, "or this dark shows nothing");
        asked.ShouldBeLessThan(1.05f * Noise);
    }

    /// <summary>What a camera reads the same in every frame, warm or not, is all there: a pattern the size of the dark's own spread is taken out as ever.</summary>
    [Fact]
    public void ACamerasFixedPatternIsTakenOutAsEver()
    {
        var (random, pattern) = (new Random(17), new float[Size, Size]);
        for (var i = 0; i < Size * Size; i++)
        {
            pattern[i / Size, i % Size] = Noise * Gauss(random);
        }
        var warm = WarmPhotosites(0.13);
        var dark = Dark(warm, pattern: pattern);

        var asked = Grain(new Calibrator(Dark: dark) { Warmth = DarkWarmth.Of(dark, isMosaic: true) }.Apply(Light(warm, static _ => 0.3f, pattern: pattern)), warm);

        output.WriteLine($"a light with a grain of {Noise} and a fixed pattern of as much has {asked:0.0} once that is out");
        asked.ShouldBeLessThan(1.06f * Noise);
    }

    /// <summary>A dark is gone through in bands of rows at once, and into how many changes nothing: the same photosites of every class are asked for, and a light loses the same to the bit.</summary>
    [Theory]
    [InlineData(true, 2)]
    [InlineData(true, 7)]
    [InlineData(false, 64)]
    [InlineData(true, 100_000)]
    public void IntoHowManyBandsADarkIsCutChangesNothing(bool isMosaic, int bands)
    {
        // So many that not every warm one is looked at for the middle of them.
        var warm = WarmPhotosites(0.3);
        var dark = Dark(warm);
        var random = new Random(12);
        for (var i = 0; i < 300; i++)
        {
            // Some are full in the dark, and say nothing.
            dark.GetChannelArray(0)[random.Next(Size), random.Next(Size)] = 65_535f;
        }

        var (whole, cut) = (DarkWarmth.Of(dark, isMosaic, 1).ShouldNotBeNull(), DarkWarmth.Of(dark, isMosaic, bands).ShouldNotBeNull());

        whole.AskedOnes.Count(static one => one.Class == 0).ShouldBe(20_000, "premise: of the coolest class there are more than are asked");
        cut.AskedOnes.AsSpan().SequenceEqual(whole.AskedOnes.AsSpan()).ShouldBeTrue("the same photosites, in the same order");
        cut.Count.ShouldBe(whole.Count);
        whole.Count.ShouldBeGreaterThanOrEqualTo(40_000, "premise: every second warm one is looked at, or fewer");
        cut.Middle.ShouldBe(whole.Middle);
        var (expected, got) = (LightLessItsPartOf(whole), LightLessItsPartOf(cut));
        got.GetChannelSpan(0).SequenceEqual(expected.GetChannelSpan(0)).ShouldBeTrue("the same light, to the bit");

        Image LightLessItsPartOf(DarkWarmth warmth) => new Calibrator(Dark: dark) { Warmth = warmth }.Apply(Light(warm, static _ => 0.4f));
    }

    /// <summary>A dark with too few warm photosites to ask a light by is subtracted as it is.</summary>
    [Fact]
    public void ACooledCamerasDarkIsNotAsked()
    {
        DarkWarmth.Of(Dark(WarmPhotosites(0.0008)), isMosaic: true).ShouldBeNull("a cooled camera's hundred hot photosites are known defects");
        DarkWarmth.Of(ImageOf(static (_, _) => Offset), isMosaic: true).ShouldBeNull();
    }

    /// <summary>Where the sky is dark the whole dark takes a warm photosite under zero, and what is under zero is lost: it has to be asked before.</summary>
    [Fact]
    public void ADarkSkyIsNotCutOffAtZero()
    {
        var warm = WarmPhotosites(0.13);
        var dark = Dark(warm);

        var plain = new Calibrator(Dark: dark).Apply(Light(warm, static _ => 0.3f, sky: 260f)).GetChannelArray(0);
        var asked = new Calibrator(Dark: dark) { Warmth = DarkWarmth.Of(dark, isMosaic: true) }.Apply(Light(warm, static _ => 0.3f, sky: 260f)).GetChannelArray(0);

        Zeros(plain).ShouldBeGreaterThan(5000, "or this light shows nothing");
        // The darkest colour has six tenths of that sky, four times the noise.
        Zeros(asked).ShouldBeLessThan(50);

        static int Zeros(float[,] plane) => plane.Cast<float>().Count(static v => v == 0f);
    }

    /// <summary>
    /// A stack of a night that never moved, where every light has its pits at the same place of the sky and no clip can tell: with a dark of three times the lights' warmth it has the grain it has with one that fits.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AStackOfANightColderThanItsDarkHasNoPits()
    {
        var ct = TestContext.Current.CancellationToken;
        const float inTheLights = 0.3f;
        var random = new Random(26);
        var warm = new float[RgbBayerSyntheticFixture.FrameSize, RgbBayerSyntheticFixture.FrameSize];
        for (var i = 0; i < warm.Length; i++)
        {
            warm[i / RgbBayerSyntheticFixture.FrameSize, i % RgbBayerSyntheticFixture.FrameSize] = random.NextDouble() < 0.13 ? 30f - (60f * MathF.Log(1f - random.NextSingle())) : 0f;
        }

        var (fits, warmer) = (await GrainWithADarkOf(inTheLights), await GrainWithADarkOf(1f));
        output.WriteLine($"grain of the sky in one frame, in thousandths of it: {fits:0.00} with a dark as warm as the lights, {warmer:0.00} with one of {1f / inTheLights:0.0} times that");
        warmer.ShouldBeLessThan(1.1f * fits);

        async Task<float> GrainWithADarkOf(float part)
        {
            using var workspace = new TempStackingWorkspace();
            RgbBayerSyntheticFixture.WriteSyntheticLights(workspace.LightsDir, 8, int.MaxValue, static _ => (0, 0), raw => Add(raw, inTheLights));
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Directory.CreateDirectory(Path.Combine(workspace.RootDir, "DARK")).FullName, raw => Add(raw, part));
            var options = new StackingOptions(DataRoot: workspace.RootDir, OutputDir: workspace.OutputDir, ForcedStrategy: IntegrationStrategyKind.InRamAllFrames);
            var results = new List<GroupResult>();
            await foreach (var result in new StackingPipeline(options, new XunitLogger(output), catalogDb: null).RunAsync(ct))
            {
                results.Add(result);
            }
            var made = results.ShouldHaveSingleItem();
            made.FramesMatched.ShouldBeGreaterThan(3);
            Image.TryReadFitsFile(made.MasterFitsPath.ShouldNotBeNull(), out var stack).ShouldBeTrue();

            var plane = stack.ShouldNotBeNull().GetChannelArray(1);
            var (steps, sky) = (new List<float>(), new List<float>());
            for (var y = 16; y < plane.GetLength(0) - 16; y++)
            {
                for (var x = 16; x < plane.GetLength(1) - 16; x++)
                {
                    steps.Add(plane[y, x] - plane[y, x - 3]);
                    sky.Add(plane[y, x]);
                }
            }
            // Of one frame: the two stacks need not be of as many, for a gate drops a frame that has a star less than the others.
            return MathF.Sqrt(made.FramesMatched) * 1000f * 1.4826f * StatisticsHelper.MedianAndMad(steps.ToArray()).Mad / MathF.Sqrt(2f) / StatisticsHelper.MedianFast(sky.ToArray());
        }

        void Add(float[,] raw, float part)
        {
            for (var i = 0; i < warm.Length; i++)
            {
                raw[i / RgbBayerSyntheticFixture.FrameSize, i % RgbBayerSyntheticFixture.FrameSize] += part * warm[i / RgbBayerSyntheticFixture.FrameSize, i % RgbBayerSyntheticFixture.FrameSize];
            }
        }
    }

    // How far the warm photosites lie off those of their colour beside them, in the middle.
    private static float OffTheSky(Image calibrated, float[,] warm, float from = 0f, float to = float.MaxValue)
    {
        var plane = calibrated.GetChannelArray(0);
        var off = new List<float>();
        for (var y = 2; y < Size - 2; y++)
        {
            for (var x = 2; x < Size - 2; x++)
            {
                if (warm[y, x] > from && warm[y, x] <= to)
                {
                    float[] beside = [.. new[] { (-2, -2), (-2, 0), (-2, 2), (0, -2), (0, 2), (2, -2), (2, 0), (2, 2) }.Where(d => warm[y + d.Item1, x + d.Item2] == 0f).Select(d => plane[y + d.Item1, x + d.Item2])];
                    if (beside.Length > 2)
                    {
                        off.Add(plane[y, x] - StatisticsHelper.MedianFast(beside));
                    }
                }
            }
        }
        return StatisticsHelper.MedianFast(off.ToArray());
    }

    private static float[,] WarmPhotosites(double share)
    {
        var (random, warm) = (new Random(11), new float[Size, Size]);
        for (var i = 0; i < Size * Size; i++)
        {
            warm[i / Size, i % Size] = random.NextDouble() < share ? 150f - (900f * MathF.Log(1f - random.NextSingle())) : 0f;
        }
        return warm;
    }

    private static Image Dark(float[,] warm, float noise = DarkNoise, float[,]? pattern = null)
    {
        var random = new Random(5);
        return ImageOf((x, y) => Offset + warm[y, x] + (pattern?[y, x] ?? 0f) + (noise * Gauss(random)));
    }

    // The spread of the photosites that are not warm over their own colour's beside them, but what eight neighbours' middle one adds to it, where no star stands.
    private static float Grain(Image calibrated, float[,] warm)
    {
        var plane = calibrated.GetChannelArray(0);
        var off = new List<float>();
        for (var y = 2; y < Size - 2; y++)
        {
            for (var x = 2; x < Size - 2; x++)
            {
                if (warm[y, x] == 0f && warm[y, x - 2] == 0f && warm[y, x + 2] == 0f)
                {
                    off.Add(plane[y, x] - ((plane[y, x - 2] + plane[y, x + 2]) / 2f));
                }
            }
        }
        return 1.4826f * StatisticsHelper.MedianAndMad(off.ToArray()).Mad / MathF.Sqrt(1.5f);
    }

    // A mosaic: the sky with its colours and some stars, the grain, and a part of the dark's warmth.
    private static Image Light(float[,] warm, Func<float, float> part, float sky = Sky, float[,]? pattern = null)
    {
        var (random, stars) = (new Random(7), new float[Size, Size]);
        for (var s = 0; s < 150; s++)
        {
            var (sx, sy, height) = (Size * random.NextSingle(), Size * random.NextSingle(), 100f + (20_000f * MathF.Pow(random.NextSingle(), 5f)));
            for (var y = Math.Max(0, (int)sy - 7); y < Math.Min(Size, (int)sy + 8); y++)
            {
                for (var x = Math.Max(0, (int)sx - 7); x < Math.Min(Size, (int)sx + 8); x++)
                {
                    stars[y, x] += height * MathF.Exp(-(((x - sx) * (x - sx)) + ((y - sy) * (y - sy))) / 3.4f);
                }
            }
        }
        return ImageOf((x, y) => Offset + (((y & 1) + (x & 1)) switch { 0 => 0.6f, 1 => 1f, _ => 0.7f } * (sky + stars[y, x])) + (warm[y, x] > 0f ? part(warm[y, x]) * warm[y, x] : 0f) + (pattern?[y, x] ?? 0f) + (Noise * Gauss(random)));
    }

    private static float Gauss(Random random) => MathF.Sqrt(-2f * MathF.Log(1f - random.NextSingle())) * MathF.Cos(2f * MathF.PI * random.NextSingle());

    private static Image ImageOf(Func<int, int, float> at)
    {
        var plane = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                plane[y, x] = at(x, y);
            }
        }
        return new Image([plane], BitDepth.Int16, 65535f, 0f, 0f, new ImageMeta("warm", DateTime.UnixEpoch, TimeSpan.FromSeconds(240), FrameType.Light, "", 4.63f, 4.63f, 250,
            FocuserPositions.None, Filter.Unknown, 1, 1, 16f, SensorType.RGGB, 0, 0, RowOrder.TopDown, float.NaN, float.NaN));
    }
}
