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
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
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
        sky.Take(workspace.LightsDir, "Vela panel 1", (0, 0), count: 5);
        sky.Take(workspace.LightsDir, "Vela panel 2", (0.66, 0), count: 3);
        static StackingOptions FourAtLeast(StackingOptions options) => options with { DrizzleOptions = new DrizzleOptions(MinFrameCount: 4), QualityRejectSigma = 0f };

        var stated = await StackAsync(workspace, sky.Catalogue, static options => FourAtLeast(options) with { ForcedStrategy = IntegrationStrategyKind.BayerDrizzle });

        stated.MasterFitsPath.ShouldBeNull();
        stated.SkipReason.ShouldContain("in every panel of a mosaic, and panel 2 (Vela panel 2) has 3: --drizzle-min-frames");

        var log = new RecordingLogger(new XunitLogger(output));
        var chosen = await StackAsync(workspace, sky.Catalogue, FourAtLeast, log);

        chosen.FramesMatched.ShouldBe(8);
        DrizzleStrategy.Is(chosen.Strategy.ShouldNotBeNull()).ShouldBeFalse();
        log.Messages.ShouldContain(static line => line.Contains("1 of 2 panels could be drizzled, and panel 2 (Vela panel 2) is not") && line.Contains("so none is"));
        log.Messages.Count(static line => line.Contains("[strategy] picked")).ShouldBe(2);
        log.Messages.ShouldNotContain(static line => line.Contains("[strategy] picked BayerDrizzle"));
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

    /// <summary>Photos that do not say where they point have no plate solution either, however good the catalogue is. The log says that it was that.</summary>
    [Fact]
    public async Task WherePhotosDoNotSayWhereTheyPointTheLogSaysSo()
    {
        using var workspace = new TempStackingWorkspace();
        var sky = await DrawnSky.OfAsync(SensorType.Monochrome, TestContext.Current.CancellationToken);
        sky.Take(workspace.LightsDir, "Vela", (0, 0), count: 2, saysWhere: false);
        sky.Take(workspace.LightsDir, "Vela", (0.66, 0), count: 2, saysWhere: false);

        var log = new RecordingLogger(new XunitLogger(output));
        var result = await StackAsync(workspace, sky.Catalogue, static options => options, log);

        result.FramesMatched.ShouldBe(4);
        log.Messages.ShouldContain(static line => line.Contains("does not say where it points"));
        log.Messages.ShouldContain(static line => line.Contains("as if the sky were flat") && !line.Contains("no star catalogue"));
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
    private sealed class DrawnSky
    {
        public const int Side = 800;

        private const double Ra = 8.58, Dec = -45.2;
        private const double Sigma = 1.15;
        private const double Around = 6.0;

        private readonly LensCamera _camera = new(focalLength: 60.0, bend: 0.002, Side);
        private readonly SensorType _sensor;
        private readonly Random _random = new(7);
        private readonly WCS _plane = new(Ra, Dec) { CD1_1 = 1, CD1_2 = 0, CD2_1 = 0, CD2_2 = 1, CRPix1 = 0, CRPix2 = 0 };
        private int _taken;

        private DrawnSky(SensorType sensor, ICelestialObjectDB catalogue) => (_sensor, Catalogue) = (sensor, catalogue);

        public ICelestialObjectDB Catalogue { get; }

        public static async Task<DrawnSky> OfAsync(SensorType sensor, CancellationToken cancellationToken) => new(sensor, await SharedCatalogDB.InitAsync(cancellationToken));

        /// <summary>Photos of the panel that lies at <paramref name="at"/>, in sides of a photo, each pointed and turned a little differently, every third on the other side of the meridian.</summary>
        public void Take(string folder, string name, (double X, double Y) at, int count, double transparency = 1.0, double background = 450, bool saysWhere = true)
        {
            var side = Side * _camera.DegreesPerPixel;
            for (var i = 0; i < count; i++)
            {
                var pointed = _plane.PixelToSky(side * (at.X + Off(0.015)), side * (at.Y + Off(0.015))).ShouldNotBeNull();
                var light = _camera.Pointed(pointed.RA, pointed.Dec, (i % 3 == 2 ? Math.PI : 0) + Off(0.01), mirrored: false);
                var meta = new ImageMeta
                {
                    Instrument = "Drawn", ObjectName = name, FrameType = FrameType.Light, SensorType = _sensor,
                    ExposureStartTime = new DateTimeOffset(2026, 3, 14, 11, 0, 0, TimeSpan.Zero).AddMinutes(2 * _taken), ExposureDuration = TimeSpan.FromSeconds(60),
                    PixelSizeX = 3.76f, PixelSizeY = 3.76f, FocalLength = 60, BinX = 1, BinY = 1, CCDTemperature = -5f, Gain = 100, Offset = 25,
                    TargetRA = saysWhere ? pointed.RA : double.NaN, TargetDec = saysWhere ? pointed.Dec : double.NaN,
                };
                new Image([Draw(light, transparency, background)], BitDepth.Int16, 65535f, 0f, 0f, meta).WriteToFitsFile(Path.Combine(folder, $"light_{_taken++:D3}.fits"));
            }
        }

        private float[,] Draw(WCS light, double transparency, double background)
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
            for (var y = 0; y < Side; y++)
            {
                for (var x = 0; x < Side; x++)
                {
                    // Twelve even numbers make a bell curve, near enough.
                    var bell = -6.0;
                    for (var i = 0; i < 12; i++)
                    {
                        bell += _random.NextDouble();
                    }
                    plane[y, x] = Math.Clamp(MathF.Round(plane[y, x] + (float)(bell * Math.Sqrt(9 + (plane[y, x] / 4)))), 0f, 65535f);
                }
            }
            return plane;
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
