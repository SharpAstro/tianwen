using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.HighPerformance;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.Comets;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <c>tianwen stack --mosaic</c> from end to end, on photos of the real sky: the catalogue's stars as a camera with a short lens draws them, panel after panel.
/// </summary>
public class MosaicStackTests(ITestOutputHelper output)
{
    // Three panels in an L, two thirds of a photo apart, in sides of a photo.
    private static readonly (double X, double Y)[] Ell = [(0, 0), (0.68, 0.04), (0.05, -0.7)];

    /// <summary>
    /// Panels that are filed under three names become one picture with nothing cropped off, whose plate solution is right to a fraction of a pixel in every corner and whose stars are equally bright
    /// in every panel, though one was taken through haze and each under another sky. Drizzled, each photosite is laid where the sky has it; otherwise each pixel is read from there.
    /// </summary>
    [Theory]
    [InlineData(IntegrationStrategyKind.BayerDrizzle, 5)]
    [InlineData(IntegrationStrategyKind.InRamAllFrames, 3)]
    public async Task ThePanelsBecomeOnePictureOfTheSky(IntegrationStrategyKind strategy, int count)
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        var sky = await DrawnSky.OfAsync(SensorType.RGGB, ct);
        for (var p = 0; p < Ell.Length; p++)
        {
            sky.Take(workspace.LightsDir, $"Vela panel {p + 1}", Ell[p], count, transparency: p == 1 ? 0.8 : 1.0, background: 400 + (110 * p));
        }

        var result = await StackAsync(workspace, sky.Catalogue, options => options with { ForcedStrategy = strategy, DrizzleOptions = new DrizzleOptions(MinFrameCount: 4), QualityRejectSigma = 0f });

        result.SkipReason.ShouldBeEmpty();
        (result.FramesAttempted, result.FramesMatched).ShouldBe((3 * count, 3 * count));
        result.Strategy.ShouldBe(strategy);
        var path = result.MasterFitsPath.ShouldNotBeNull();
        Path.GetFileName(path).ShouldStartWith("master_Vela_mosaic_");
        Image.TryReadFitsFile(path, out var master, out var solution).ShouldBeTrue();
        var wcs = solution.ShouldNotBeNull();
        master.ShouldNotBeNull();
        master.ImageMeta.ObjectName.ShouldBe("Vela");

        // All of it, and it says so.
        master.Width.ShouldBeGreaterThan((int)(1.6 * DrawnSky.Side));
        master.Height.ShouldBeGreaterThan((int)(1.6 * DrawnSky.Side));
        master.ImageMeta.Alignment.ShouldNotBeNull().IsMosaic.ShouldBeTrue();
        master.ImageMeta.StackSection.ShouldBe(new PixelRect(0, 0, master.Width, master.Height));
        Directory.GetFiles(workspace.OutputDir, "*_autocrop*").ShouldBeEmpty();
        IntegrationFitsWriter.TryReadCoverageMap(path, out var coverage).ShouldBeTrue();
        master.CoverageCropRectangle(coverage.ShouldNotBeNull()).ShouldBe(new PixelRect(0, 0, master.Width, master.Height), "the viewer shows the empty corner as well");

        var stars = sky.MeasuredOn(master, wcs);
        stars.Length.ShouldBeGreaterThan(150);
        var off = stars.Select(static star => star.Off).Order().ToArray();
        var ofPanels = Enumerable.Range(0, Ell.Length).Select(p => sky.BrightnessIn(stars, Ell[p])).ToArray();
        output.WriteLine($"{master.Width} x {master.Height}, {stars.Length} stars: the middle one lies {off[off.Length / 2]:F3} px off, 95 % within {off[(int)(0.95 * off.Length)]:F3}, the worst {off[^1]:F3}; "
            + $"their brightness by panel, of the first one's: {string.Join(" / ", ofPanels.Select(each => (each / ofPanels[0]).ToString("F4")))}");
        off[(int)(0.95 * off.Length)].ShouldBeLessThan(0.3);
        // The sky is as high everywhere: in squares of 40 px, wherever half of one or more has data.
        for (var c = 0; c < master.ChannelCount; c++)
        {
            var levels = SkyOf(master.GetChannelArray(c));
            var middle = levels.Order().ElementAt(levels.Length / 2);
            output.WriteLine($"colour {c}: the sky lies between {levels.Min() / middle:P1} and {levels.Max() / middle:P1} of its middle");
            levels.ShouldAllBe(level => level > 0.985f * middle && level < 1.025f * middle);
        }
        ofPanels.Max().ShouldBeLessThan(1.01 * ofPanels.Min());

        var manifest = (await StackManifest.TryReadAsync(StackManifest.PathFor(path), ct)).ShouldNotBeNull();
        manifest.IsMosaic.ShouldBeTrue();
        manifest.Frames.Count(static frame => frame.Fate is FrameFate.Matched).ShouldBe(3 * count);
    }

    /// <summary>
    /// A panel that was gone back to six days later, under the Moon, with another exposure and gain, the lens a stop wider and framed a little differently. Each night is calibrated with its own dark
    /// and flat, for with the other one's the corners would come out a sixth too dark. And it is combined by itself and brought to the others' brightness by its stars: its own sky says that they are
    /// half as bright, so in one stack with the first night they would be, along a line, where only the second one reaches.
    /// </summary>
    [Fact]
    public async Task ANightOfItsOwnSettingsFlatAndMoonIsAPartOfTheSamePicture()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        var sky = await DrawnSky.OfAsync(SensorType.RGGB, ct);
        var dark = new DrawnSky.Night(new DateTimeOffset(2026, 3, 14, 21, 0, 0, TimeSpan.Zero), Seconds: 60, Gain: 100, Starlight: 1, Sky: 450, Dark: 150, InTheCorners: 0.70);
        var moonlit = new DrawnSky.Night(new DateTimeOffset(2026, 3, 20, 21, 0, 0, TimeSpan.Zero), Seconds: 120, Gain: 200, Starlight: 3, Sky: 2700, Dark: 300, InTheCorners: 0.55);
        foreach (var night in new[] { dark, moonlit })
        {
            sky.TakeDarksAndFlats(workspace.RootDir, night);
        }
        sky.Take(workspace.LightsDir, "Vela panel 1", (0, 0), count: 5, night: dark);
        sky.Take(workspace.LightsDir, "Vela panel 2", (0.68, 0.04), count: 5, night: dark);
        sky.Take(workspace.LightsDir, "Vela panel 2", (0.80, 0.12), count: 5, night: moonlit);

        var log = new RecordingLogger(new XunitLogger(output));
        var result = await StackAsync(workspace, sky.Catalogue, static options => options with
        {
            ForcedStrategy = IntegrationStrategyKind.BayerDrizzle, DrizzleOptions = new DrizzleOptions(MinFrameCount: 4), QualityRejectSigma = 0f,
        }, log);

        result.SkipReason.ShouldBeEmpty();
        (result.FramesAttempted, result.FramesMatched).ShouldBe((15, 15));
        log.Messages.ShouldContain(static line => line.Contains("10 lights of 2026-03-14, 60 s, gain 100:"));
        log.Messages.ShouldContain(static line => line.Contains("5 lights of 2026-03-20, 120 s, gain 200:"));
        Image.TryReadFitsFile(result.MasterFitsPath.ShouldNotBeNull(), out var master, out var solution).ShouldBeTrue();
        var stars = sky.MeasuredOn(master.ShouldNotBeNull(), solution.ShouldNotBeNull());
        var first = sky.BrightnessIn(stars, Ell[0]);
        // Beyond the first night's edge.
        var onlyMoonlit = stars.Where(static star => star.X > 1.2 || star.Y > 0.56).Select(static star => star.Brightness).Order().ToArray();
        output.WriteLine($"{onlyMoonlit.Length} stars that the second night alone shows are {onlyMoonlit[onlyMoonlit.Length / 2] / first:F4} times as bright as the first panel's");
        onlyMoonlit.Length.ShouldBeGreaterThan(5);
        (onlyMoonlit[onlyMoonlit.Length / 2] / first).ShouldBeInRange(0.96, 1.04);
        log.Messages.ShouldContain(static line => line.Contains("1 of 2 panels are of several nights or camera settings: they are combined in 2 parts"));
        for (var c = 0; c < master.ChannelCount; c++)
        {
            var levels = SkyOf(master.GetChannelArray(c));
            var middle = levels.Order().ElementAt(levels.Length / 2);
            output.WriteLine($"colour {c}: the sky lies between {levels.Min() / middle:P1} and {levels.Max() / middle:P1} of its middle");
            levels.ShouldAllBe(level => level > 0.98f * middle && level < 1.03f * middle);
        }
    }

    /// <summary>
    /// A panel of two nights, one of which the telescope was not moved on from one photo to the next. The panel as a whole lies far enough apart to be drizzled, and that night by itself does not,
    /// so the panel is one stack and the mosaic is drizzled all the same.
    /// </summary>
    [Fact]
    public async Task ANightThatWasNotDitheredIsNoPartOfItsOwnInADrizzledMosaic()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        var sky = await DrawnSky.OfAsync(SensorType.RGGB, ct);
        var first = new DrawnSky.Night(new DateTimeOffset(2026, 3, 14, 21, 0, 0, TimeSpan.Zero), Seconds: 60, Gain: 100, Starlight: 1, Sky: 450, Dark: 150, InTheCorners: 0.70);
        var second = first with { At = first.At.AddDays(6) };
        foreach (var night in new[] { first, second })
        {
            sky.TakeDarksAndFlats(workspace.RootDir, night);
        }
        // So many that they feed a drizzle evenly, wherever chance puts them.
        sky.Take(workspace.LightsDir, "Vela panel 1", (0, 0), count: 12, night: first);
        sky.Take(workspace.LightsDir, "Vela panel 2", (0.68, 0.04), count: 16, night: first);
        sky.Take(workspace.LightsDir, "Vela panel 2", (0.68, 0.04), count: 4, night: second, dithered: false);

        var log = new RecordingLogger(new XunitLogger(output));
        // The cloud judge is off: it finds drawn noise patchy now and then, and every light is wanted here.
        var result = await StackAsync(workspace, sky.Catalogue, static options => options with { DrizzleOptions = new DrizzleOptions(MinFrameCount: 4), QualityRejectSigma = 0f, RejectCloud = false }, log);

        result.SkipReason.ShouldBeEmpty();
        (result.FramesAttempted, result.FramesMatched).ShouldBe((32, 32));
        DrizzleStrategy.Is(result.Strategy.ShouldNotBeNull()).ShouldBeTrue();
        log.Messages.ShouldContain(static line => line.Contains("Vela panel 2: 2026-03-20") && line.Contains("were moved too little") && line.Contains("their panel is one stack"));
        log.Messages.Count(static line => line.Contains("[strategy] picked")).ShouldBe(2);
    }

    /// <summary>Which part of a panel the photos of a set go into: sets of three letters' photos, three of a kind being enough for a part.</summary>
    [Theory]
    [InlineData("aaaa", "0000")] // one set
    [InlineData("aabb", "0000")] // none is large enough
    [InlineData("bbbaaaa", "1110000")] // the largest first
    [InlineData("aaaab", "00000")] // a single one goes with the largest
    [InlineData("aaaabbbc", "00001110")]
    [InlineData("aaabcde", "0005555")] // those that are left make a part together
    public void APanelsSetsAreCombinedByThemselvesWhereTheyAreLargeEnough(string sets, string parts)
        => string.Concat(StackingPipeline.PartsByTheirSets([.. sets], least: 3)).ShouldBe(parts);

    /// <summary>
    /// What cannot be a part of it is left out, and said: photos of another part of the sky, which would make the picture mostly empty, and a panel of a single photo.
    /// </summary>
    [Fact]
    public async Task PhotosOfAnotherSkyAndALonePhotoAreLeftOut()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        var sky = await DrawnSky.OfAsync(SensorType.Monochrome, ct);
        sky.Take(workspace.LightsDir, "HD 74167", (0, 0), count: 3);
        sky.Take(workspace.LightsDir, "HD 73882", (0.66, 0), count: 3);
        sky.Take(workspace.LightsDir, "HD 72127", (0, 0.68), count: 1);
        sky.Take(workspace.LightsDir, "elsewhere", (9.0, 3.0), count: 2);

        var log = new RecordingLogger(new XunitLogger(output));
        var result = await StackAsync(workspace, sky.Catalogue, static options => options, log);

        result.SkipReason.ShouldBeEmpty();
        (result.FramesAttempted, result.FramesMatched).ShouldBe((9, 6));
        Path.GetFileName(result.MasterFitsPath.ShouldNotBeNull()).ShouldStartWith("master_mosaic_");
        log.Messages.ShouldContain(static line => line.Contains("lie so far from the others"));
        log.Messages.ShouldContain(static line => line.Contains("(HD 72127) is left out: a stack needs two lights"));
        log.Messages.Count(static line => line.Contains("SKIP (no place in the mosaic: ") && line.Contains(" stars did not match any panel of the mosaic")).ShouldBe(2);
        var fates = (await StackManifest.TryReadAsync(StackManifest.PathFor(result.MasterFitsPath), ct)).ShouldNotBeNull().Frames.CountBy(static frame => frame.Fate).ToDictionary();
        fates.ShouldBe(new Dictionary<FrameFate, int> { [FrameFate.Matched] = 6, [FrameFate.SkippedAloneInItsPanel] = 1, [FrameFate.SkippedNoQuadFit] = 2 }, ignoreOrder: true);
    }

    /// <summary>
    /// One panel has too few photos for a drizzle and the other has enough. One of them drizzled beside the other demosaiced would be a picture of two grains, so none is; and where the drizzle was
    /// asked for, that is refused before anything is combined, with the panel and what lowers the minimum.
    /// </summary>
    [Fact]
    public async Task AMosaicIsDrizzledWholeOrNotAtAll()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        var sky = await DrawnSky.OfAsync(SensorType.RGGB, ct);
        sky.Take(workspace.LightsDir, "Vela panel 1", (0, 0), count: 12);
        sky.Take(workspace.LightsDir, "Vela panel 2", (0.66, 0), count: 3);
        static StackingOptions FourAtLeast(StackingOptions options) => options with { DrizzleOptions = new DrizzleOptions(MinFrameCount: 4), QualityRejectSigma = 0f };

        var stated = await StackAsync(workspace, sky.Catalogue, static options => FourAtLeast(options) with { ForcedStrategy = IntegrationStrategyKind.BayerDrizzle });

        stated.MasterFitsPath.ShouldBeNull();
        stated.SkipReason.ShouldContain("in every panel of a mosaic, and panel 2 (Vela panel 2) has 3: --drizzle-min-frames");

        var log = new RecordingLogger(new XunitLogger(output));
        var chosen = await StackAsync(workspace, sky.Catalogue, FourAtLeast, log);

        chosen.FramesMatched.ShouldBe(15);
        DrizzleStrategy.Is(chosen.Strategy.ShouldNotBeNull()).ShouldBeFalse();
        log.Messages.ShouldContain(static line => line.Contains("1 of 2 panels could be drizzled, and panel 2 (Vela panel 2) is not") && line.Contains("so none is"));
        log.Messages.Count(static line => line.Contains("[strategy] picked")).ShouldBe(2);
        log.Messages.ShouldNotContain(static line => line.Contains("[strategy] picked BayerDrizzle"));
    }

    /// <summary>
    /// Dew on the sensor, and a panel with no photo that shows the sky under it: its two are pointed alike, and both have the drops. The other panel has photos without them, which tell nothing about
    /// the first one's sky. So the mosaic has three holes there, and who fills them sees no ring.
    /// </summary>
    [Fact]
    public async Task APanelThatNothingShowsUnderTheDewHasHolesAndNoRings()
    {
        using var workspace = new TempStackingWorkspace();
        var sky = await DrawnSky.OfAsync(SensorType.RGGB, TestContext.Current.CancellationToken);
        sky.Take(workspace.LightsDir, "Vela panel 1", (0, 0), count: 2, dithered: false, onSensor: Dew);
        sky.Take(workspace.LightsDir, "Vela panel 2", (0.68, 0.04), count: 8, onSensor: Dew);
        sky.Take(workspace.LightsDir, "Vela panel 2", (0.68, 0.04), count: 4);

        var log = new RecordingLogger(new XunitLogger(output));
        var result = await StackAsync(workspace, sky.Catalogue, static options => options with { ForcedStrategy = IntegrationStrategyKind.InRamAllFrames, QualityRejectSigma = 0f, RejectCloud = false }, log);

        result.FramesMatched.ShouldBe(14);
        log.Messages.ShouldContain(static line => line.Contains("at 3 places (dew)") && line.Contains("under 3 of them"));
        log.Messages.ShouldContain(static line => line.Contains("[dew]") && line.Contains("have no data in one colour or more"));
        Image.TryReadFitsFile(result.MasterFitsPath.ShouldNotBeNull(), out var master).ShouldBeTrue();
        var ring = master.ShouldNotBeNull().AbsentPixels();
        (int Channel, int X, int Y)[] holes = [.. from channel in Enumerable.Range(0, master.ChannelCount)
                                                  from y in Enumerable.Range(0, master.Height)
                                                  from x in Enumerable.Range(0, master.Width)
                                                  where float.IsNaN(master[channel, y, x]) && !(ring is { } absent && absent[y, x])
                                                  select (channel, x, y)];
        holes.Length.ShouldBeInRange(3 * 3 * 150, 3 * 3 * 600, "three drops, 16 photosites across, in three colours");
        master.FillInteriorHolesInPlace().ShouldBe(holes.Length);
        for (var channel = 0; channel < master.ChannelCount; channel++)
        {
            var usual = StatisticsHelper.MedianFast([.. master.GetChannelArray(channel).Cast<float>().Where(static v => v > 0f)]);
            // A drop's ring has a fifteenth of the sky's light, and what the demosaic made of its edge would be dark too.
            holes.Where(hole => hole.Channel == channel).Min(hole => Enumerable.Range(0, 49).Min(k => master[channel, hole.Y - 3 + (k / 7), hole.X - 3 + (k % 7)])).ShouldBeGreaterThan(0.8f * usual);
        }

        // Three small lenses near the middle of the sensor, where only their own panel reaches: a ring that takes nearly all light.
        static void Dew(float[,] plane)
        {
            foreach (var (x, y) in new[] { (400, 300), (330, 480), (480, 430) })
            {
                for (var row = y - 8; row <= y + 8; row++)
                {
                    for (var column = x - 8; column <= x + 8; column++)
                    {
                        var part = Math.Sqrt(((column - x) * (column - x)) + ((row - y) * (row - y))) / 8;
                        plane[row, column] *= part > 1.0 ? 1f : part > 0.45 ? 0.07f : 2.4f;
                    }
                }
            }
        }
    }

    /// <summary>Without a star catalogue the panels are laid side by side by their stars alone, and the log says what that costs.</summary>
    [Fact]
    public async Task WithoutACatalogueThePanelsAreLaidFlat()
    {
        using var workspace = new TempStackingWorkspace();
        var sky = await DrawnSky.OfAsync(SensorType.Monochrome, TestContext.Current.CancellationToken);
        sky.Take(workspace.LightsDir, "Vela", (0, 0), count: 3);
        sky.Take(workspace.LightsDir, "Vela", (0.66, 0), count: 3);

        var log = new RecordingLogger(new XunitLogger(output));
        var result = await StackAsync(workspace, catalogue: null, static options => options, log);

        result.FramesMatched.ShouldBe(6);
        Image.TryReadFitsFile(result.MasterFitsPath.ShouldNotBeNull(), out var master, out var solution).ShouldBeTrue();
        solution?.HasCDMatrix.ShouldNotBe(true);
        master.ShouldNotBeNull().Width.ShouldBeInRange((int)(1.6 * DrawnSky.Side), (int)(1.75 * DrawnSky.Side));
        log.Messages.ShouldContain(static line => line.Contains("as if the sky were flat") && line.Contains("no star catalogue"));
    }

    /// <summary>
    /// Photos whose headers do not say where they point are laid on the sky as others are, one panel beside the other or all of one: their stars say it. Such a stack was laid flat, and its picture had no
    /// place on the sky, so its colours were not measured by its stars either.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PhotosThatDoNotSayWhereTheyPointAreLaidOnTheSkyByTheirStars(bool mosaic)
    {
        using var workspace = new TempStackingWorkspace();
        var sky = await DrawnSky.OfAsync(SensorType.Monochrome, TestContext.Current.CancellationToken);
        sky.Take(workspace.LightsDir, "Vela", (0, 0), count: 2, saysWhere: false);
        sky.Take(workspace.LightsDir, "Vela", (mosaic ? 0.66 : 0, 0), count: 2, saysWhere: false);

        var log = new RecordingLogger(new XunitLogger(output));
        var result = await StackAsync(workspace, sky.Catalogue, options => options with { Mosaic = mosaic }, log);

        result.FramesMatched.ShouldBe(4);
        log.Messages.ShouldContain(static line => line.Contains("the frame states no place"), "premise: no header of these photos says it");
        log.Messages.ShouldNotContain(static line => line.Contains("as if the sky were flat"));
        Image.TryReadFitsFile(result.MasterFitsPath.ShouldNotBeNull(), out var master, out var solution).ShouldBeTrue();
        var stars = sky.MeasuredOn(master.ShouldNotBeNull(), solution.ShouldNotBeNull());
        stars.Length.ShouldBeGreaterThan(60);
        stars.Select(static star => star.Off).Order().ElementAt((int)(0.95 * stars.Length)).ShouldBeLessThan(0.5);
    }

    /// <summary>What a mosaic cannot be stacked with is refused in words, before a photo is read.</summary>
    [Fact]
    public void WhatAMosaicCannotBeStackedWithIsRefused()
    {
        var mosaic = new StackingOptions("in", "out") { Mosaic = true };

        mosaic.MosaicRefusal.ShouldBeNull();
        (mosaic with { CometDesignation = "10P" }).MosaicRefusal.ShouldNotBeNull().ShouldContain("comet");
        (mosaic with { RemoveStarsPerFrame = true }).MosaicRefusal.ShouldNotBeNull().ShouldContain("stars");
        (mosaic with { SplitByPierSide = true }).MosaicRefusal.ShouldNotBeNull().ShouldContain("meridian");
        (mosaic with { ManifestPath = "x.manifest.json" }).MosaicRefusal.ShouldNotBeNull().ShouldContain("manifest");
        (mosaic with { Mosaic = false, SplitByPierSide = true }).MosaicRefusal.ShouldBeNull();
    }

    private static float[] SkyOf(float[,] plane)
    {
        const int Side = 40;
        var levels = new List<float>();
        for (var top = 0; top + Side <= plane.GetLength(0); top += Side)
        {
            for (var left = 0; left + Side <= plane.GetLength(1); left += Side)
            {
                var some = new List<float>(Side * Side);
                for (var y = top; y < top + Side; y++)
                {
                    for (var x = left; x < left + Side; x++)
                    {
                        if (float.IsFinite(plane[y, x]))
                        {
                            some.Add(plane[y, x]);
                        }
                    }
                }
                if (some.Count >= Side * Side / 2)
                {
                    some.Sort();
                    levels.Add(some[some.Count / 2]);
                }
            }
        }
        return [.. levels];
    }

    private async Task<GroupResult> StackAsync(TempStackingWorkspace workspace, ICelestialObjectDB? catalogue, Func<StackingOptions, StackingOptions> with, RecordingLogger? log = null)
    {
        var options = with(new StackingOptions(workspace.RootDir, workspace.OutputDir, RenderOutputs: MasterRenderOutputs.None) { Mosaic = true });
        var results = new List<GroupResult>();
        await foreach (var result in new StackingPipeline(options, log ?? new RecordingLogger(new XunitLogger(output)), catalogue).RunAsync(TestContext.Current.CancellationToken))
        {
            results.Add(result);
        }
        return results.ShouldHaveSingleItem();
    }

    /// <summary>The real sky about a place in Vela, as a camera of <see cref="Side"/> by <see cref="Side"/> pixels draws it through a lens of 60 mm that puts the corners 0.4 % farther out.</summary>
    internal sealed class DrawnSky
    {
        public const int Side = 800;

        private const double Ra = 8.58, Dec = -45.2;
        private const double Sigma = 1.15;
        private const double Around = 6.0;
        private const float Latitude = -37.8f, Longitude = 145.0f;

        private static readonly DateTimeOffset Evening = new(2026, 3, 14, 11, 0, 0, TimeSpan.Zero);

        private readonly LensCamera _camera = new(focalLength: 60.0, bend: 0.002, Side);
        private readonly SensorType _sensor;
        private readonly Random _random = new(7);
        private readonly WCS _plane = new(Ra, Dec) { CD1_1 = 1, CD1_2 = 0, CD2_1 = 0, CD2_2 = 1, CRPix1 = 0, CRPix2 = 0 };
        private int _taken;

        private DrawnSky(SensorType sensor, ICelestialObjectDB catalogue) => (_sensor, Catalogue) = (sensor, catalogue);

        public ICelestialObjectDB Catalogue { get; }

        public static async Task<DrawnSky> OfAsync(SensorType sensor, CancellationToken cancellationToken) => new(sensor, await SharedCatalogDB.InitAsync(cancellationToken));

        /// <summary>What a night's photos have in common.</summary>
        /// <param name="At">When the first one is taken.</param>
        /// <param name="Seconds">Their exposure.</param>
        /// <param name="Gain">The camera's gain.</param>
        /// <param name="Starlight">How many times as bright their stars come out as those of a photo of no night in particular.</param>
        /// <param name="Sky">The sky, counts.</param>
        /// <param name="Dark">What the camera adds, counts.</param>
        /// <param name="InTheCorners">The share of the light that the lens leaves the corners.</param>
        public sealed record Night(DateTimeOffset At, double Seconds, short Gain, double Starlight, double Sky, double Dark, double InTheCorners)
        {
            /// <summary>The share of the light that it leaves a place.</summary>
            public double Shade(int x, int y)
            {
                const double Middle = (Side - 1) / 2.0;
                return 1 - ((1 - InTheCorners) * (((x - Middle) * (x - Middle)) + ((y - Middle) * (y - Middle))) / (2 * Middle * Middle));
            }
        }

        /// <summary>Six darks and six flats of <paramref name="night"/>, in folders of their own under <paramref name="root"/>.</summary>
        public void TakeDarksAndFlats(string root, Night night)
        {
            var meta = MetaOf(night.At.AddHours(-1), night) with { FrameType = FrameType.Dark };
            var folders = new[] { "DARK", "FLAT" }.Select(kind => Directory.CreateDirectory(Path.Combine(root, kind, $"{night.At:yyyy-MM-dd}")).FullName).ToArray();
            for (var i = 0; i < 6; i++)
            {
                var (dark, flat) = (new float[Side, Side], new float[Side, Side]);
                for (var y = 0; y < Side; y++)
                {
                    for (var x = 0; x < Side; x++)
                    {
                        (dark[y, x], flat[y, x]) = (Counted(night.Dark), Counted(night.Shade(x, y) * 30000));
                    }
                }
                Write(dark, meta, folders[0], $"dark_{i}.fits");
                Write(flat, meta with { FrameType = FrameType.Flat, ExposureDuration = TimeSpan.FromSeconds(1) }, folders[1], $"flat_{i}.fits");
            }
        }

        private static void Write(float[,] plane, ImageMeta meta, string folder, string name) => new Image([plane], BitDepth.Int16, 65535f, 0f, 0f, meta).WriteToFitsFile(Path.Combine(folder, name));

        private ImageMeta MetaOf(DateTimeOffset at, Night? night) => new()
        {
            Instrument = "Drawn", SensorType = _sensor, ExposureStartTime = at, ExposureDuration = TimeSpan.FromSeconds(night?.Seconds ?? 60),
            PixelSizeX = 3.76f, PixelSizeY = 3.76f, FocalLength = 60, BinX = 1, BinY = 1, CCDTemperature = -5f, Gain = night?.Gain ?? 100, Offset = 25,
        };

        /// <summary>Photos of the panel that lies at <paramref name="at"/>, in sides of a photo, each pointed and turned a little differently, every third on the other side of the meridian; not <paramref name="dithered"/>, all alike.
        /// <paramref name="onSensor"/> is what lies on the sensor of each.</summary>
        public void Take(string folder, string name, (double X, double Y) at, int count, double transparency = 1.0, double background = 450, bool saysWhere = true, Night? night = null, bool dithered = true,
            Action<float[,]>? onSensor = null)
            => Take(folder, name, at, count, transparency, background, saysWhere, night, dithered, comet: null, onSensor);

        /// <summary>Photos of one field, taken from a place that they state, in which a comet passes: a round coma that no star comes near in size, 60 px an hour. Its track goes from ten minutes before the first to ten after the last.</summary>
        public CometTrack TakeWithAComet(string folder, int count)
        {
            var from = Evening.AddMinutes(2 * _taken);
            (double Ra, double Dec) Comet(DateTimeOffset at)
            {
                var moved = (at - from).TotalHours * 60;
                return _plane.PixelToSky((40 + (0.8 * moved)) * _camera.DegreesPerPixel, (25 + (0.6 * moved)) * _camera.DegreesPerPixel).ShouldNotBeNull();
            }

            Take(folder, "Comet", (0, 0), count, transparency: 1.0, background: 450, saysWhere: true, night: null, dithered: true, Comet, onSensor: null);
            var samples = Enumerable.Range(-2, (2 * count / 5) + 5).Select(i => from.AddMinutes(5 * i)).Select(at => (At: at, Where: Comet(at)));
            return new CometTrack(CometTrack.CurrentSchemaVersion, CometTrack.Horizons, "Drawn", Latitude, Longitude, 0, [.. samples.Select(static s => new EphemerisSample(s.At, s.Where.Ra * 15, s.Where.Dec))]);
        }

        private void Take(string folder, string name, (double X, double Y) at, int count, double transparency, double background, bool saysWhere, Night? night, bool dithered, Func<DateTimeOffset, (double Ra, double Dec)>? comet, Action<float[,]>? onSensor)
        {
            var side = Side * _camera.DegreesPerPixel;
            for (var i = 0; i < count; i++)
            {
                var by = dithered ? 1 : 0;
                var pointed = _plane.PixelToSky(side * (at.X + (by * Off(0.015))), side * (at.Y + (by * Off(0.015)))).ShouldNotBeNull();
                var light = _camera.Pointed(pointed.RA, pointed.Dec, (i % 3 == 2 ? Math.PI : 0) + (by * Off(0.01)), mirrored: false);
                var meta = MetaOf((night?.At ?? Evening).AddMinutes(2 * _taken), night) with
                {
                    ObjectName = name, FrameType = FrameType.Light, TargetRA = saysWhere ? pointed.RA : double.NaN, TargetDec = saysWhere ? pointed.Dec : double.NaN,
                };
                if (comet is not null)
                {
                    meta = meta with { Latitude = Latitude, Longitude = Longitude };
                }
                var plane = Draw(light, transparency * (night?.Starlight ?? 1), night?.Sky ?? background, night, comet?.Invoke(meta.ExposureStartTime + (meta.ExposureDuration / 2)));
                onSensor?.Invoke(plane);
                Write(plane, meta, folder, $"light_{_taken++:D3}.fits");
            }
        }

        private float[,] Draw(WCS light, double transparency, double background, Night? night, (double Ra, double Dec)? comet)
        {
            var plane = new float[Side, Side];
            plane.AsSpan2D().Fill((float)background);
            foreach (var star in StarsAbout(light.CenterRA, light.CenterDec, 0.75 * Side * _camera.DegreesPerPixel))
            {
                if (_camera.Drawn(light, star.Ra, star.Dec) is not { X: > -8 and < Side + 8, Y: > -8 and < Side + 8 } at)
                {
                    continue;
                }
                var peak = transparency * Flux(star.Magnitude) * _camera.AfterItsFlat(at.X, at.Y) / (2 * Math.PI * Sigma * Sigma);
                for (var y = Math.Max(0, (int)at.Y - 6); y <= Math.Min(Side - 1, (int)at.Y + 7); y++)
                {
                    for (var x = Math.Max(0, (int)at.X - 6); x <= Math.Min(Side - 1, (int)at.X + 7); x++)
                    {
                        plane[y, x] += (float)(peak * Math.Exp(-(((x - at.X) * (x - at.X)) + ((y - at.Y) * (y - at.Y))) / (2 * Sigma * Sigma)));
                    }
                }
            }
            if (comet is { } body && _camera.Drawn(light, body.Ra, body.Dec) is { } middle)
            {
                const double Coma = 6;
                for (var y = Math.Max(0, (int)middle.Y - 30); y <= Math.Min(Side - 1, (int)middle.Y + 30); y++)
                {
                    for (var x = Math.Max(0, (int)middle.X - 30); x <= Math.Min(Side - 1, (int)middle.X + 30); x++)
                    {
                        plane[y, x] += (float)(3000 * Math.Exp(-(((x - middle.X) * (x - middle.X)) + ((y - middle.Y) * (y - middle.Y))) / (2 * Coma * Coma)));
                    }
                }
            }
            for (var y = 0; y < Side; y++)
            {
                for (var x = 0; x < Side; x++)
                {
                    plane[y, x] = Counted(night is null ? plane[y, x] : night.Dark + (night.Shade(x, y) * plane[y, x]));
                }
            }
            return plane;
        }

        // What the camera counts of that much light, with its noise.
        private float Counted(double light)
        {
            // Twelve even numbers make a bell curve, near enough.
            var bell = -6.0;
            for (var i = 0; i < 12; i++)
            {
                bell += _random.NextDouble();
            }
            return Math.Clamp(MathF.Round((float)light + (float)(bell * Math.Sqrt(9 + (light / 4)))), 0f, 65535f);
        }

        // Some stars are in the catalogue under two numbers.
        private IEnumerable<(double Ra, double Dec, double Magnitude)> StarsAbout(double ra, double dec, double radius)
            => CatalogStarCounter.EnumerateFieldStars(Catalogue, ra, dec, radius).Select(static star => (star.RA, star.Dec, (double)star.V_Mag)).Where(static star => star.Item3 <= 11.5).Distinct();

        // The brightest stay under what the sensor holds.
        private static double Flux(double magnitude) => 60000 * Math.Pow(10, -0.4 * (Math.Max(magnitude, 6.5) - 7.5));

        /// <summary>
        /// The stars of 7.6 to 10 mag with no other near them, as the picture's own plate solution says where they are: how far from there each is, px, and how bright beside what the catalogue says.
        /// </summary>
        public ImmutableArray<(double Off, double Brightness, double X, double Y)> MeasuredOn(Image master, WCS wcs)
        {
            var plane = master.GetChannelArray(master.ChannelCount / 2);
            var (height, width) = (plane.GetLength(0), plane.GetLength(1));
            var drawn = StarsAbout(Ra, Dec, 1.6 * Side * _camera.DegreesPerPixel)
                .Select(star => (At: wcs.SkyToPixel(star.Ra, star.Dec), star.Magnitude, Sky: _plane.SkyToPixel(star.Ra, star.Dec)))
                .Where(static star => star.At is not null && star.Sky is not null).Select(static star => (X: star.At.GetValueOrDefault().X, Y: star.At.GetValueOrDefault().Y, star.Magnitude, Sky: star.Sky.GetValueOrDefault())).ToArray();
            var side = Side * _camera.DegreesPerPixel;
            var measured = ImmutableArray.CreateBuilder<(double, double, double, double)>();
            foreach (var star in drawn.Where(star => star.Magnitude is > 7.6 and < 10 && star.X > 12 && star.Y > 12 && star.X < width - 13 && star.Y < height - 13))
            {
                if (drawn.Any(other => other != star && Math.Abs(other.X - star.X) < Around + 6 && Math.Abs(other.Y - star.Y) < Around + 6 && other.Magnitude < star.Magnitude + 4))
                {
                    continue;
                }
                if (Weighed(plane, star.X, star.Y) is { } found)
                {
                    measured.Add((Math.Sqrt(((found.X - star.X) * (found.X - star.X)) + ((found.Y - star.Y) * (found.Y - star.Y))), found.Light / Flux(star.Magnitude), star.Sky.X / side, star.Sky.Y / side));
                }
            }
            return measured.ToImmutable();
        }

        /// <summary>The middle star's brightness of those that only the panel at <paramref name="at"/> shows, or all but.</summary>
        public double BrightnessIn(ImmutableArray<(double Off, double Brightness, double X, double Y)> stars, (double X, double Y) at)
        {
            // Beyond the panel's middle, seen from the others.
            var (middleX, middleY) = (Ell.Average(static each => each.X), Ell.Average(static each => each.Y));
            var own = stars.Where(star => Math.Abs(star.X - at.X) < 0.45 && Math.Abs(star.Y - at.Y) < 0.45 && ((star.X - at.X) * (at.X - middleX)) + ((star.Y - at.Y) * (at.Y - middleY)) > 0)
                .Select(static star => star.Brightness).Order().ToArray();
            own.Length.ShouldBeGreaterThan(15);
            return own[own.Length / 2];
        }

        // The light over the sky round a place, within Around pixels of it, and its middle. Null where a part of it has no data.
        private static (double X, double Y, double Light)? Weighed(float[,] plane, double aboutX, double aboutY)
        {
            var (cx, cy) = ((int)Math.Round(aboutX), (int)Math.Round(aboutY));
            var rim = new List<float>();
            for (var y = cy - 11; y <= cy + 11; y++)
            {
                for (var x = cx - 11; x <= cx + 11; x++)
                {
                    if (!float.IsFinite(plane[y, x]))
                    {
                        return null;
                    }
                    if (Math.Max(Math.Abs(y - cy), Math.Abs(x - cx)) > 8)
                    {
                        rim.Add(plane[y, x]);
                    }
                }
            }
            rim.Sort();
            var sky = rim[rim.Count / 2];
            double sum = 0, sumX = 0, sumY = 0;
            for (var y = cy - 6; y <= cy + 6; y++)
            {
                for (var x = cx - 6; x <= cx + 6; x++)
                {
                    var over = plane[y, x] - sky;
                    (sum, sumX, sumY) = (sum + over, sumX + (over * x), sumY + (over * y));
                }
            }
            return sum <= 0 ? null : (sumX / sum, sumY / sum, sum);
        }

        private double Off(double by) => ((2 * _random.NextDouble()) - 1) * by;
    }
}
