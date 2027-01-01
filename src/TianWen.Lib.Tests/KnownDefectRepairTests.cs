using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The sensor's known defects in a stack that demosaics (#453). Only a drizzle left them out until then; every other stack trusted a clip across its frames,
/// which cannot take out what no frame disagrees with. The Rosette of 2021-12-31 was eleven subs that never moved, of a camera without a cooler: of the 1,963
/// coloured dots of its stack 1,948 were among the hottest hundredth of its dark, whose map was empty because more photosites were warm than a map may hold. The comet
/// 12P of 2024-06-23 had no dark, stood at two pointings, and kept some 430 dots that the lights' own map knew.
/// </summary>
public sealed class KnownDefectRepairTests(ITestOutputHelper output) : IDisposable
{
    /// <summary>What a hot photosite adds in the dark, in ADU, on a floor of 80 to 84.</summary>
    private const float DarkCurrent = 2000f;

    /// <summary>The lights were this much warmer, so a sixth of it is left after the dark: 320 ADU where the noise of a stack of eight is about 11.</summary>
    private const float Warmer = 1.16f;

    /// <summary>What stands this many spreads of its surroundings over them is a dot. The grain of a stack does not reach 5.</summary>
    private const float Dot = 8f;

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    [Fact(Timeout = 120_000)]
    public async Task ANightThatNeverMovedHasNoDotsWhereItsDarkIsHot()
    {
        var ct = TestContext.Current.CancellationToken;
        var plain = PlainPlaces((await RegisterAsync([], Still, 8, withDark: true, 8f, ct)).Master);

        var unmasked = await RegisterAsync(plain, Still, 8, withDark: true, hotPixelSigma: 0f, ct);
        var night = await RegisterAsync(plain, Still, 8, withDark: true, hotPixelSigma: 8f, ct);

        night.MasterStrategy.ShouldBe(IntegrationStrategyKind.Float16Staged);
        output.WriteLine($"{plain.Length} hot photosites; dots with no map: {DotsOf(unmasked, plain)}, with it: {DotsOf(night, plain)}");
        DotsOf(unmasked, plain).ShouldBe(plain.Length, "without the map every one of them is a dot, or this night shows nothing");
        DotsOf(night, plain).ShouldBe(0);
        await TheTilersSubIsTheStacksAsync(night, ct);
    }

    /// <summary>
    /// The Lobster of 2022-05-29: 21 subs within a pixel, drizzled, and 6,085 pixels of the picture had no data, for a hot photosite left out was the only one its cell had. Enough frames for a drizzle do not
    /// make one of a night that never moved.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ANightThatNeverMovedIsNotDrizzledAndHasNoHoles()
    {
        const int Enough = 10;   // and some to spare: the quality gate may drop a frame
        var ct = TestContext.Current.CancellationToken;
        var plain = PlainPlaces((await RegisterAsync([], Still, 8, withDark: true, 8f, ct)).Master);

        var still = await RegisterAsync(plain, Still, Enough + 4, withDark: true, 8f, ct, drizzleMinFrames: Enough);
        var moved = await RegisterAsync(plain, RgbBayerSyntheticFixture.Moved, Enough + 4, withDark: true, 8f, ct, drizzleMinFrames: Enough);

        moved.MasterStrategy.ShouldBe(IntegrationStrategyKind.BayerDrizzle, "or the frames are not enough, and this night shows nothing");
        still.MasterStrategy.ShouldBe(IntegrationStrategyKind.Float16Staged);
        still.Master.GetChannelSpan(0).ToArray().Count(static v => !float.IsFinite(v)).ShouldBe(0);
        DotsOf(still, plain).ShouldBe(0);
    }

    [Fact(Timeout = 120_000)]
    public async Task ANightAtTwoPointingsHasNoDotsWithoutADarkEither()
    {
        var ct = TestContext.Current.CancellationToken;
        // Four subs, then eight at another pointing: two thirds of the frames agree about a photosite's place in the sky.
        static (double, double) TwoPointings(int i) => i < 4 ? (0, 0) : (9, 6);
        // Nothing says beforehand that they are no stars, so they are few beside the night's 43 stars.
        ImmutableArray<(int X, int Y)> plain = [.. PlainPlaces((await RegisterAsync([], TwoPointings, 12, withDark: false, 8f, ct)).Master).Where(static (_, i) => i % 6 == 0)];

        var unmasked = await RegisterAsync(plain, TwoPointings, 12, withDark: false, hotPixelSigma: 0f, ct);
        var night = await RegisterAsync(plain, TwoPointings, 12, withDark: false, hotPixelSigma: 8f, ct);

        output.WriteLine($"{plain.Length} hot photosites; dots with no map: {DotsOf(unmasked, plain)}, with the lights' own: {DotsOf(night, plain)}");
        DotsOf(unmasked, plain).ShouldBeGreaterThan(plain.Length / 2);
        DotsOf(night, plain).ShouldBe(0);
    }

    /// <summary>
    /// The Seagull of 2022-02-05: no dark at its exposure and temperature, and two pointings too near each other for the lights to tell a hot photosite from a star. Of its 498
    /// coloured dots 321 lay on photosites that the camera's other darks hold, which nobody asked.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ANightThatNoDarkFitsHasItsHotPhotositesFromAnotherDark()
    {
        var ct = TestContext.Current.CancellationToken;
        var plain = PlainPlaces((await RegisterAsync([], Still, 8, withDark: false, 8f, ct)).Master);

        var unmasked = await RegisterAsync(plain, Still, 8, withDark: false, 8f, ct);
        var night = await RegisterAsync(plain, Still, 8, withDark: false, 8f, ct, withAnotherDark: true);

        output.WriteLine($"{plain.Length} hot photosites; dots with no dark: {DotsOf(unmasked, plain)}, with another's map: {DotsOf(night, plain)}");
        DotsOf(unmasked, plain).ShouldBe(plain.Length, "the lights alone cannot tell, or this night shows nothing");
        DotsOf(night, plain).ShouldBe(0);
        // Nothing was subtracted: the sky stands where it stood.
        Sky(night.Master).ShouldBe(Sky(unmasked.Master), 1f);

        static float Sky(Image stack) => StatisticsHelper.MedianFast([.. stack.GetChannelSpan(1).ToArray().Where(float.IsFinite)]);
    }

    /// <summary>
    /// The Lobster of 2022-05-29: the camera's dark was twelve weeks old, and some fifty photosites had gone bad since. The sky hardly moved, so nothing but the dark of two months later could tell them
    /// from stars.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task APhotositeThatWentBadSinceTheDarkIsKnownFromOneTakenAfterTheNight()
    {
        var ct = TestContext.Current.CancellationToken;
        var plain = PlainPlaces((await RegisterAsync([], Still, 8, withDark: true, 8f, ct)).Master);

        var unaware = await RegisterAsync(plain, Still, 8, withDark: true, 8f, ct, wentBadSinceTheDark: true);
        var night = await RegisterAsync(plain, Still, 8, withDark: true, 8f, ct, withAnotherDark: true, wentBadSinceTheDark: true);

        output.WriteLine($"{plain.Length} photosites went bad; dots with the dark before the night: {DotsOf(unaware, plain)}, with the one after it too: {DotsOf(night, plain)}");
        DotsOf(unaware, plain).ShouldBe(plain.Length, "the dark before the night cannot know them, or this night shows nothing");
        DotsOf(night, plain).ShouldBe(0);
    }

    /// <summary>The same in the stacker a person runs: darks four times as long as the lights are not subtracted, and say which photosites are hot.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AStackThatNoDarkFitsHasItsHotPhotositesFromTheDarksThatAreThere()
    {
        var ct = TestContext.Current.CancellationToken;
        var plain = PlainPlaces(await StackAsync([], IntegrationStrategyKind.InRamAllFrames, 8f, ct, darkSeconds: 4.0));

        var unmasked = await StackAsync(plain, IntegrationStrategyKind.InRamAllFrames, 0f, ct, darkSeconds: 4.0);
        var night = await StackAsync(plain, IntegrationStrategyKind.InRamAllFrames, 8f, ct, darkSeconds: 4.0);

        plain.Count(p => IsDot(unmasked, p, reach: 2)).ShouldBe(plain.Length);
        plain.Count(p => IsDot(night, p, reach: 2)).ShouldBe(0);
    }

    /// <summary>The stacker a person runs, by a strategy that takes warped frames and by the one that demosaics its own.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(IntegrationStrategyKind.InRamAllFrames)]
    [InlineData(IntegrationStrategyKind.TilePipelined)]
    public async Task AStackByAnyStrategyHasNoDotsWhereItsDarkIsHot(IntegrationStrategyKind strategy)
    {
        var ct = TestContext.Current.CancellationToken;
        // The colours are left where they lie: with a bad photosite under every star there is, their alignment would read the lens by those, a third of a pixel in the corners.
        var clean = await StackAsync([], strategy, 8f, ct, alignsColours: false);
        var (plain, tops) = (PlainPlaces(clean), StarTops());

        var unmasked = await StackAsync([.. plain, .. tops], strategy, 0f, ct, alignsColours: false);
        var night = await StackAsync([.. plain, .. tops], strategy, 8f, ct, alignsColours: false);

        // The canvas of a night that never moved is the sensor's, a pixel wider at the most.
        output.WriteLine($"{plain.Length} hot photosites; dots with no map: {plain.Count(p => IsDot(unmasked, p, reach: 2))}, with it: {plain.Count(p => IsDot(night, p, reach: 2))}");
        plain.Count(p => IsDot(unmasked, p, reach: 2)).ShouldBe(plain.Length);
        plain.Count(p => IsDot(night, p, reach: 2)).ShouldBe(0);
        // Every star has a hot photosite under its top as well, which five times out of six has more left of it than the star's own light there, and is about as high as without in every colour. What a
        // faint one had is a guess by what is beside it, whichever way the light is demosaiced.
        var (its, whole) = (OnCanvas(night, tops), OnCanvas(clean, tops));
        var kept = Enumerable.Range(0, tops.Length).Select(i => Enumerable.Range(0, clean.ChannelCount).Min(c => Height(night, c, its[i]) / Height(clean, c, whole[i]))).Order().ToArray();
        output.WriteLine($"{kept.Length} stars with a hot photosite under the top; of its height the colour that lost most has {kept[0]:0.00} at the least, {kept[kept.Length / 2]:0.00} in the middle");
        kept[0].ShouldBeGreaterThan(0.7f);
        kept[kept.Length / 20].ShouldBeGreaterThan(0.85f);
    }

    /// <summary>
    /// A camera without a cooler: one photosite in seven stands over eight times the noise of its own dark, some by thousands. The map holds no more of
    /// a lattice than <see cref="BadPixelDetection.DefaultMaxMaskedFraction"/>, and what it holds are the hottest; it was empty.
    /// </summary>
    [Fact]
    public void AWarmDarkMasksItsHottestPhotosites()
    {
        const int size = 512;
        var random = new Random(5);
        var plane = new float[size, size];
        var current = new List<float>[] { [], [], [], [] };
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var own = random.NextDouble() < 0.14 ? 150f - 500f * MathF.Log(1f - random.NextSingle()) : 0f;
                plane[y, x] = 1000f + 10f * (random.NextSingle() + random.NextSingle() - 1f) + own;
                current[(y & 1) * 2 + (x & 1)].Add(own);
            }
        }
        var meta = new ImageMeta("warm", DateTime.UnixEpoch, TimeSpan.FromSeconds(240), FrameType.Dark, "", 4.63f, 4.63f, 250, FocuserPositions.None, Filter.Unknown,
            1, 1, 28f, SensorType.RGGB, 0, 0, RowOrder.TopDown, float.NaN, float.NaN);
        var dark = new Image([plane], BitDepth.Float32, 65535f, 0f, 0f, meta);

        var mask = BadPixelDetection.BuildMaskFromDark(dark, 8f).ShouldNotBeNull().ShouldHaveSingleItem();

        for (var lattice = 0; lattice < 4; lattice++)
        {
            var hottest = current[lattice].Order().ToArray();
            var (masked, coolest) = (0, float.MaxValue);
            for (var y = lattice >> 1; y < size; y += 2)
            {
                for (var x = lattice & 1; x < size; x += 2)
                {
                    if (mask[y, x])
                    {
                        masked++;
                        coolest = MathF.Min(coolest, current[lattice][y / 2 * (size / 2) + x / 2]);
                    }
                }
            }
            output.WriteLine($"lattice {lattice}: {masked} of {hottest.Length} masked, the coolest at {coolest:0} ADU of dark current; the hottest hundredth starts at {hottest[^(hottest.Length / 100)]:0}");
            masked.ShouldBe(hottest.Length / 100, "all that the map may hold");
            // A photosite is judged over its neighbours, one of which may be warm itself, so the order is the current's but for that.
            coolest.ShouldBeGreaterThan(0.8f * hottest[^(hottest.Length / 100)]);
        }
    }

    /// <summary>
    /// A star that lies on a masked photosite. The middle one of its own colour is two photosites off, where a small star has next to no light, so with that in its place the
    /// star loses one colour at its top; on a night that never moved it is the same star in every frame. On the Rosette 324 of 7,584 stars lost a fifth or more of a colour that way.
    /// </summary>
    [Theory]
    [InlineData(1.8f)]
    [InlineData(2.5f)]
    [InlineData(4.5f)]
    public void AStarOnAMaskedPhotositeKeepsItsLightInAStack(float fwhm)
    {
        const float left = 40f;
        var frame = new StarsOnAMosaic(fwhm);
        var mask = new BitMatrix(StarsOnAMosaic.Size, StarsOnAMosaic.Size);
        foreach (var (x, y) in frame.Tops)
        {
            // What a hot photosite has left once the dark is off, four times the noise.
            (mask[y, x], frame.Plane[y, x]) = (true, frame.Plane[y, x] + left);
        }

        var forStars = BadPixelDetection.WithMaskedFromNeighbours(frame.Image, [mask]).GetChannelArray(0);
        var forAStack = BadPixelDetection.WithMaskedFromNeighbours(frame.Image, [mask], keepStars: true).GetChannelArray(0);

        var lost = Errors(forStars);
        var kept = Errors(forAStack);
        output.WriteLine($"{kept.Length} star tops {fwhm} px wide; error in parts of the star's light there, 5 / 50 / 95 in 100: {kept[kept.Length / 20]:0.00} / {kept[kept.Length / 2]:0.00} / "
            + $"{kept[^(kept.Length / 20)]:0.00}, by its own colour alone {lost[lost.Length / 2]:0.00}");
        Math.Abs(kept[kept.Length / 2]).ShouldBeLessThan(0.06f);
        kept[kept.Length / 20].ShouldBeGreaterThan(-0.35f);
        kept[^(kept.Length / 20)].ShouldBeLessThan(0.15f);
        lost[lost.Length / 2].ShouldBeLessThan(fwhm < 3f ? -0.7f : -0.3f, "or this scene shows nothing");

        float[] Errors(float[,] repaired) => [.. frame.Tops.Select(p => (repaired[p.Y, p.X] - StarsOnAMosaic.Sky - frame.Light[p.Y, p.X]) / frame.Light[p.Y, p.X]).Order()];
    }

    /// <summary>Where no star is, a hot photosite is gone from a stack as well, and one that is hotter than any star stands no higher on a star than what is beside it bears out.</summary>
    [Fact]
    public void AHotPhotositeIsNoStarToTheRepairAndRunsAwayWithNone()
    {
        var frame = new StarsOnAMosaic(2.5f);
        var mask = new BitMatrix(StarsOnAMosaic.Size, StarsOnAMosaic.Size);
        ImmutableArray<(int X, int Y)> plain = [.. from y in Enumerable.Range(0, 11) from x in Enumerable.Range(0, 11) select (13 + 24 * x + (y & 1), 13 + 24 * y + (x & 1))];
        foreach (var (x, y) in (IEnumerable<(int X, int Y)>)[.. plain, .. frame.Tops])
        {
            (mask[y, x], frame.Plane[y, x]) = (true, frame.Plane[y, x] + 40_000f);
        }

        var repaired = BadPixelDetection.WithMaskedFromNeighbours(frame.Image, [mask], keepStars: true).GetChannelArray(0);

        plain.Max(p => Math.Abs(repaired[p.Y, p.X] - StarsOnAMosaic.Sky)).ShouldBeLessThan(5f * StarsOnAMosaic.Noise);
        frame.Tops.Max(p => (repaired[p.Y, p.X] - StarsOnAMosaic.Sky) / frame.Light[p.Y, p.X]).ShouldBeLessThan(3f);
    }

    /// <summary>A mosaic of noisy sky with a star every 24 px, its middle anywhere on its photosite, its three colours unequal.</summary>
    private sealed class StarsOnAMosaic
    {
        public const int Size = 288;
        public const float Sky = 1000f, Noise = 10f;

        public StarsOnAMosaic(float fwhm)
        {
            var random = new Random(7);
            var tops = ImmutableArray.CreateBuilder<(int X, int Y)>();
            for (var row = 24; row < Size - 12; row += 24)
            {
                for (var column = 24; column < Size - 12; column += 24)
                {
                    var (at, peak) = ((X: column + random.Next(-3, 4), Y: row + random.Next(-3, 4)), 500f + 1500f * random.NextSingle());
                    var (cx, cy) = (at.X + random.NextSingle() - 0.5f, at.Y + random.NextSingle() - 0.5f);
                    for (var y = at.Y - 10; y <= at.Y + 10; y++)
                    {
                        for (var x = at.X - 10; x <= at.X + 10; x++)
                        {
                            var colour = ((y & 1) + (x & 1)) switch { 0 => 0.8f, 1 => 1f, _ => 0.6f };
                            Light[y, x] += peak * colour * MathF.Exp(-4f * MathF.Log(2f) * (((x - cx) * (x - cx)) + ((y - cy) * (y - cy))) / (fwhm * fwhm));
                        }
                    }
                    tops.Add(at);
                }
            }
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    var normal = MathF.Sqrt(-2f * MathF.Log(1f - random.NextSingle())) * MathF.Cos(2f * MathF.PI * random.NextSingle());
                    Plane[y, x] = Sky + Light[y, x] + (Noise * normal);
                }
            }
            Tops = tops.ToImmutable();
            Image = new Image([Plane], BitDepth.Float32, 65535f, 0f, 0f, new ImageMeta("stars", DateTime.UnixEpoch, TimeSpan.FromSeconds(60), FrameType.Light, "", 3.76f, 3.76f, 250,
                FocuserPositions.None, Filter.Unknown, 1, 1, 0f, SensorType.RGGB, 0, 0, RowOrder.TopDown, float.NaN, float.NaN));
        }

        public float[,] Plane { get; } = new float[Size, Size];

        /// <summary>The stars' light alone.</summary>
        public float[,] Light { get; } = new float[Size, Size];

        public ImmutableArray<(int X, int Y)> Tops { get; }

        public Image Image { get; }
    }

    private static (double, double) Still(int frame) => (0, 0);

    private static Action<float[,]> Hot(ImmutableArray<(int X, int Y)> places, float adu) => plane =>
    {
        foreach (var (x, y) in places)
        {
            plane[y, x] += adu;
        }
    };

    private async Task<SessionRegistrar.RegisteredSession> RegisterAsync(
        ImmutableArray<(int X, int Y)> hot, Func<int, (double, double)> offsetOf, int count, bool withDark, float hotPixelSigma, CancellationToken ct, bool withAnotherDark = false,
        int drizzleMinFrames = DrizzleStrategy.AutoSelectMinFrameCount, bool wentBadSinceTheDark = false)
    {
        var root = _folders.Create("defects").FullName;
        var (lights, darks) = (Directory.CreateDirectory(Path.Combine(root, "LIGHT")).FullName, Directory.CreateDirectory(Path.Combine(root, "DARK")).FullName);
        RgbBayerSyntheticFixture.WriteSyntheticLights(lights, count, int.MaxValue, offsetOf, Hot(hot, withDark ? DarkCurrent * Warmer : DarkCurrent * (Warmer - 1f)));
        Image? dark = null;
        if (withDark || withAnotherDark)
        {
            RgbBayerSyntheticFixture.WriteSyntheticDarks(darks, wentBadSinceTheDark ? static _ => { } : Hot(hot, DarkCurrent));
            dark = await MasterFrameBuilder.BuildDarkMasterAsync(DatasetSyntheticFixtures.ReadFrames(darks, "dark_*.fits"), ct);
        }
        Image? darkAcross = null;
        if (wentBadSinceTheDark && withAnotherDark)
        {
            var later = Directory.CreateDirectory(Path.Combine(root, "LATER")).FullName;
            RgbBayerSyntheticFixture.WriteSyntheticDarks(later, Hot(hot, DarkCurrent));
            darkAcross = await MasterFrameBuilder.BuildDarkMasterAsync(DatasetSyntheticFixtures.ReadFrames(later, "dark_*.fits"), ct);
        }
        var calibrator = withDark ? new Calibrator(Dark: dark) : null;
        var session = new ImagingSession(lights, "synth/defects", "SynthBayer", "SynthRgb", "", [.. DatasetSyntheticFixtures.ReadFrames(lights, "light_*.fits")]);
        var registered = await SessionRegistrar.RegisterAsync(session, calibrator, Path.Combine(root, "scratch"), minSubs: 4, hotPixelSigma: hotPixelSigma, defectDarks: darkAcross is null ? withDark || dark is null ? [] : [dark] : [darkAcross],
            drizzleMinFrames: drizzleMinFrames, logger: new XunitLogger(output), cancellationToken: ct);
        return registered.ShouldNotBeNull();
    }

    private async Task<Image> StackAsync(ImmutableArray<(int X, int Y)> hot, IntegrationStrategyKind strategy, float hotPixelSigma, CancellationToken ct, double darkSeconds = 1.0, bool alignsColours = true)
    {
        using var workspace = new TempStackingWorkspace();
        var darks = Directory.CreateDirectory(Path.Combine(workspace.RootDir, "DARK")).FullName;
        RgbBayerSyntheticFixture.WriteSyntheticLights(workspace.LightsDir, 8, int.MaxValue, Still, Hot(hot, DarkCurrent * Warmer));
        RgbBayerSyntheticFixture.WriteSyntheticDarks(darks, Hot(hot, DarkCurrent), darkSeconds);
        var options = new StackingOptions(DataRoot: workspace.RootDir, OutputDir: workspace.OutputDir, ForcedStrategy: strategy, HotPixelSigma: hotPixelSigma, AlignColours: alignsColours);
        await foreach (var result in new StackingPipeline(options, new XunitLogger(output), catalogDb: null).RunAsync(ct))
        {
            result.SkipReason.ShouldBeEmpty();
            Image.TryReadFitsFile(result.MasterFitsPath.ShouldNotBeNull(), out var master).ShouldBeTrue();
            return master.ShouldNotBeNull();
        }
        throw new InvalidOperationException("the stacker found no group");
    }

    /// <summary>Places on plain sky, some on each colour of the mosaic, and in no pattern that a registration could take for one of stars.</summary>
    private static ImmutableArray<(int X, int Y)> PlainPlaces(Image stack)
    {
        var random = new Random(3);
        var places = ImmutableArray.CreateBuilder<(int X, int Y)>();
        for (var row = 30; row < RgbBayerSyntheticFixture.FrameSize - 30; row += 29)
        {
            for (var column = 30; column < RgbBayerSyntheticFixture.FrameSize - 30; column += 29)
            {
                var place = (X: column + random.Next(-8, 9), Y: row + random.Next(-8, 9));
                if (!IsDot(stack, place, reach: 12, limit: 5f))
                {
                    places.Add(place);
                }
            }
        }
        for (var parity = 0; parity < 4; parity++)
        {
            places.Count(p => (p.Y & 1) * 2 + (p.X & 1) == parity).ShouldBeGreaterThan(3, "every colour of the mosaic has its hot photosites");
        }
        return places.ToImmutable();
    }

    /// <summary>The highest photosites of the drawn stars on the sensor, those that stand well out: read off a light of the night, each photosite in parts of its own colour's sky.</summary>
    private ImmutableArray<(int X, int Y)> StarTops()
    {
        var folder = _folders.Create("drawn").FullName;
        RgbBayerSyntheticFixture.WriteSyntheticLights(folder, 1, int.MaxValue, Still);
        Image.TryReadFitsFile(Path.Combine(folder, "light_00.fits"), out var light).ShouldBeTrue();
        var plane = light.ShouldNotBeNull().GetChannelArray(0).Copy();
        var (height, width) = (plane.GetLength(0), plane.GetLength(1));
        for (var place = 0; place < 4; place++)
        {
            var own = (from y in Enumerable.Range(0, height / 2) from x in Enumerable.Range(0, width / 2) select plane[(2 * y) + (place >> 1), (2 * x) + (place & 1)] - RgbBayerSyntheticFixture.DarkLevel).ToArray();
            var sky = StatisticsHelper.MedianFast(own);
            for (var y = place >> 1; y < height; y += 2)
            {
                for (var x = place & 1; x < width; x += 2)
                {
                    plane[y, x] = (plane[y, x] - RgbBayerSyntheticFixture.DarkLevel) / sky;
                }
            }
        }

        var (level, deviation) = StatisticsHelper.MedianAndMad(plane.Cast<float>().ToArray());
        var tops = ImmutableArray.CreateBuilder<(int X, int Y)>();
        for (var y = 14; y < height - 14; y++)
        {
            for (var x = 14; x < width - 14; x++)
            {
                var top = plane[y, x];
                // 30 noises of the stack of eight, as the stars that the repair was measured on had (BadPixelDetection): one light shows a fainter one no better than what the hot photosite has left.
                var isTop = top - level > 30f / MathF.Sqrt(8f) * 1.4826f * deviation;
                for (var dy = -3; dy <= 3 && isTop; dy++)
                {
                    for (var dx = -3; dx <= 3 && isTop; dx++)
                    {
                        isTop = (dy == 0 && dx == 0) || plane[y + dy, x + dx] < top;
                    }
                }
                if (isTop)
                {
                    tops.Add((x, y));
                }
            }
        }
        tops.Count.ShouldBeGreaterThan(15, "the night has its stars");
        return tops.ToImmutable();
    }

    /// <summary>Photosites of the sensor on the canvas of a night that never moved, which begins with the sensor or a pixel before it: by how the last digits of its lights' places fall.</summary>
    private static ImmutableArray<(int X, int Y)> OnCanvas(Image stack, ImmutableArray<(int X, int Y)> tops)
    {
        var green = stack.GetChannelArray(1);
        return (from down in Enumerable.Range(0, 2) from right in Enumerable.Range(0, 2) select tops.Select(p => (X: p.X + right, Y: p.Y + down)).ToImmutableArray())
            .MaxBy(moved => moved.Sum(p => green[p.Y, p.X]));
    }

    private static float Height(Image stack, int channel, (int X, int Y) at)
    {
        var plane = stack.GetChannelArray(channel);
        var around = new List<float>();
        for (var y = at.Y - 12; y <= at.Y + 12; y++)
        {
            for (var x = at.X - 12; x <= at.X + 12; x++)
            {
                around.Add(plane[y, x]);
            }
        }
        return plane[at.Y, at.X] - StatisticsHelper.MedianFast(CollectionsMarshal.AsSpan(around));
    }

    /// <summary>How many of the photosites stand as a dot somewhere they fell on the canvas.</summary>
    private static int DotsOf(SessionRegistrar.RegisteredSession night, ImmutableArray<(int X, int Y)> places)
        => places.Count(p => night.Subs.Select(s => Vector2.Transform(new Vector2(p.X, p.Y), s.TransformToCanvas))
            .Select(static at => ((int)MathF.Round(at.X), (int)MathF.Round(at.Y))).Distinct().Any(at => IsDot(night.Master, at, reach: 1)));

    private static bool IsDot(Image stack, (int X, int Y) at, int reach, float limit = Dot, int? only = null)
    {
        for (var c = only ?? 0; c < (only + 1 ?? stack.ChannelCount); c++)
        {
            var plane = stack.GetChannelArray(c);
            var around = new List<float>();
            var top = float.MinValue;
            for (var y = Math.Max(0, at.Y - 12); y <= Math.Min(stack.Height - 1, at.Y + 12); y++)
            {
                for (var x = Math.Max(0, at.X - 12); x <= Math.Min(stack.Width - 1, at.X + 12); x++)
                {
                    if (!float.IsFinite(plane[y, x]))
                    {
                        continue;
                    }
                    around.Add(plane[y, x]);
                    if (Math.Abs(y - at.Y) <= reach && Math.Abs(x - at.X) <= reach)
                    {
                        top = MathF.Max(top, plane[y, x]);
                    }
                }
            }
            var (sky, deviation) = StatisticsHelper.MedianAndMad(CollectionsMarshal.AsSpan(around));
            if (top - sky > limit * 1.4826f * deviation)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>A sub that the tiler warps again is the one the stack was made of, repaired like it (<see cref="WarpedSubSource"/>).</summary>
    private static async Task TheTilersSubIsTheStacksAsync(SessionRegistrar.RegisteredSession night, CancellationToken ct)
    {
        var source = night.WarpedSubs.ShouldNotBeNull();
        var written = await source.LoadAsync(night.Subs[0], ct);
        var again = await source.LoadAsync(night.Subs[0] with { WarpedPath = null }, ct);
        for (var c = 0; c < written.ChannelCount; c++)
        {
            SpanShould.ShouldBeTheSameAs(again.GetChannelSpan(c), written.GetChannelSpan(c), $"channel {c}");
        }
        written.Release();
        again.Release();
    }
}
