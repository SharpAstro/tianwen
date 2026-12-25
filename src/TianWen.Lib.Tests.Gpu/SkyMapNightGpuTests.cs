using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Png;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using TianWen.UI.Shared;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The atlas at night as the shaders draw it (<see cref="SkyMapColors"/>): the Milky Way, the ground and the lines have no blue, and the stars are the day's own.
/// By the table alone neither is known: a shader that does not read the hue it is given, or gives it to the stars as well, leaves every colour of the table right.
/// </summary>
/// <remarks>Skipped without Vulkan, which CI has not. A GPU test may switch the theme here: every class of this project is in the one collection.</remarks>
[Collection(GpuCollection.Name)]
public sealed class SkyMapNightGpuTests(VkSkyMapGpuFixture gpu) : IClassFixture<VkSkyMapGpuFixture>
{
    private const int Width = VkSkyMapGpuFixture.Width;
    private const int Height = VkSkyMapGpuFixture.Height;

    // The horizon tests' site and evening.
    private const double SiteLatitude = -33.9;
    private const double SiteLongitude = 18.4;
    private static readonly DateTimeOffset When = new(2026, 9, 22, 20, 0, 0, TimeSpan.Zero);

    /// <summary>Fainter than which no star is drawn: none is this bright.</summary>
    internal const float NoStars = -30f;

    internal static byte[] InTheTheme(UiThemeState state, Func<byte[]> frame)
    {
        try
        {
            GuiTheme.Apply(state, desktopIsDark: true);
            return frame();
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    [Fact]
    public async Task WhatGlowsHasNoBlueAtNightAndTheStarsAreTheDays()
    {
        if (!gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available on this host ({gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);
        var site = SiteContext.Create(SiteLatitude, SiteLongitude, When);
        var pipeline = await gpu.GetStarPipelineAsync(db, When, ct);
        // White all over, so that the whole sky of the view is lit.
        var white = new byte[64 * 32 * 4];
        Array.Fill(white, (byte)0xFF);
        gpu.Invoke(() =>
        {
            pipeline.LoadMilkyWayTexture(white, 64, 32);
            return 0;
        });

        // The northern horizon across the middle: half of the view is sky and half is ground.
        byte[] WithoutTheStars() => Render(pipeline, site, new SkyMapState { MagnitudeLimit = NoStars }, milkyWay: 0.3f);
        var glowByDay = Count(InTheTheme(UiThemeState.Dark, WithoutTheStars));
        glowByDay.Lit.ShouldBeGreaterThan(Width * Height * 9 / 10, "the sky and the ground are both lit");
        glowByDay.Blue.ShouldBeGreaterThan(Width * Height * 9 / 10, "and both have blue by day, or the night below proves nothing");
        var glowAtNight = Count(InTheTheme(UiThemeState.Night, WithoutTheStars));
        glowAtNight.Lit.ShouldBeGreaterThan(Width * Height * 9 / 10);
        glowAtNight.Blue.ShouldBe(0);

        byte[] TheStarsAlone() => Render(pipeline, site, new SkyMapState
        {
            ShowMilkyWay = false, ShowHorizon = false, ShowGrid = false, ShowConstellationBoundaries = false, ShowConstellationFigures = false,
        }, milkyWay: 0f);
        var starsByDay = InTheTheme(UiThemeState.Dark, TheStarsAlone);
        Count(starsByDay).Blue.ShouldBeGreaterThan(200, "the view has stars");
        InTheTheme(UiThemeState.Night, TheStarsAlone).AsSpan().SequenceEqual(starsByDay).ShouldBeTrue("the stars keep their colours at night");
    }

    private byte[] Render(VkSkyMapPipeline pipeline, SiteContext site, SkyMapState state, float milkyWay) => gpu.Invoke(() =>
    {
        state.Mode = SkyMapMode.Horizon;
        (state.CenterRA, state.CenterDec, state.FieldOfViewDeg) = (site.LST, 90 + SiteLatitude, 60);
        var ctx = gpu.Ctx.ShouldNotBeNull();
        var renderer = gpu.Renderer.ShouldNotBeNull();
        renderer.BeginOffscreenFrame(new RGBAColor32(0, 0, 0, 255)).ShouldBeTrue();
        pipeline.UpdateUbo(state, Width, Height, 0f, 0f, site, ctx.CurrentFrame);
        pipeline.Draw(renderer.CurrentCommandBuffer, state, Width, Height, 0f, 0f, milkyWay, default, default, default);
        renderer.EndOffscreenFrame();
        return ctx.ReadbackOffscreenRgba();
    });

    /// <summary>How many pixels of a frame are not black, and how many of them have any blue.</summary>
    internal static (int Lit, int Blue) Count(byte[] rgba)
    {
        var (lit, blue) = (0, 0);
        for (var i = 0; i + 3 < rgba.Length; i += 4)
        {
            lit += rgba[i] > 0 || rgba[i + 1] > 0 || rgba[i + 2] > 0 ? 1 : 0;
            blue += rgba[i + 2] > 0 ? 1 : 0;
        }

        return (lit, blue);
    }
}

/// <summary>
/// F12 with the atlas open: from the first frame of the night there is no blue on it but the stars', which are left out here, and the planets', which are never in
/// this view: it looks at the southern horizon from Melbourne, further from the ecliptic than its corners reach. Everything else the atlas draws is on: the grids,
/// the ground, the figures, objects with their names, a pinned one that is selected as well, the mount, the panels, and an object's photo.
/// </summary>
[Collection(GpuCollection.Name)]
public sealed class SkyMapTabAtNightGpuTests(VkObjectOverlayGpuFixture gpu, ITestOutputHelper output) : IClassFixture<VkObjectOverlayGpuFixture>
{
    private const int Width = VkObjectOverlayGpuFixture.Width;
    private const int Height = VkObjectOverlayGpuFixture.Height;
    private static readonly DateTimeOffset Instant = new DateTimeOffset(2026, 12, 26, 1, 0, 0, TimeSpan.FromHours(11));

    /// <summary>A photo of one colour, green and blue, that no other thing on the map has.</summary>
    private sealed class OneColorPhoto : IObjectPictureStore
    {
        public static readonly RGBAColor32 Color = new RGBAColor32(0x00, 0xF0, 0xE0, 0xFF);

        public Task<ObjectPicture?> GetAsync(ObjectArticleImage image, int pixels, CancellationToken cancellationToken = default)
        {
            var rgba = new byte[64 * 64 * 4];
            for (var i = 0; i < rgba.Length; i += 4)
            {
                (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]) = (Color.Red, Color.Green, Color.Blue, Color.Alpha);
            }

            return Task.FromResult<ObjectPicture?>(new ObjectPicture(64, 64, rgba));
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task FromTheFirstFrameOfTheNightNothingButTheStarsHasBlue()
    {
        if (!gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available on this host ({gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);
        db.TryLookupByIndex("NGC 104", out var tucanae).ShouldBeTrue();
        const double latitude = -37.8, longitude = 145.0;
        var site = SiteContext.Create(latitude, longitude, Instant);
        var planner = new PlannerState
        {
            ObjectDb = db, SiteLatitude = latitude, SiteLongitude = longitude, SiteTimeZone = TimeSpan.FromHours(11), PlanningDate = Instant,
            Proposals = [new ProposedObservation(new Target(tucanae.RA, tucanae.Dec, "47 Tucanae", tucanae.Index))],
        };
        var time = new FakeTimeProviderWrapper(Instant);
        var tab = gpu.Invoke(() => new VkSkyMapTab(gpu.Renderer.ShouldNotBeNull())
        {
            PictureStore = new OneColorPhoto(), FontPath = AppFace.Text, EmojiFontPath = AppFace.Emoji, DpiScale = 1f,
        });

        byte[] Frame() => gpu.Invoke(() =>
        {
            var renderer = gpu.Renderer.ShouldNotBeNull();
            renderer.BeginOffscreenFrame(GuiTheme.Palette.ContentBg).ShouldBeTrue();
            renderer.UsePalette(GuiTheme.Palette);
            tab.Render(planner, new RectF32(0, 0, Width, Height), time);
            renderer.EndOffscreenFrame();
            return gpu.Ctx.ShouldNotBeNull().ReadbackOffscreenRgba();
        });

        async Task<byte[]> FrameWithThePhotoAsync(RGBAColor32 color)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var frame = Frame();
                if (tab.OverlayPlacements > 0 && CountOf(frame, color) > 1000)
                {
                    return frame;
                }

                await Task.Delay(20, ct);
            }
        }

        Frame(); // the first frame looks at the pole; the view below is set after it
        var state = tab.State;
        state.Mode = SkyMapMode.Horizon;
        // Fifteen degrees over the horizon, below the pole.
        (state.CenterRA, state.CenterDec, state.FieldOfViewDeg) = ((site.LST + 12) % 24, -(90 + latitude + 15), 60);
        state.MagnitudeLimit = SkyMapNightGpuTests.NoStars;
        (state.ShowObjectOverlay, state.ShowDarkNebulae, state.ShowAltAzGrid) = (true, true, true);
        state.MountOverlay = new SkyMapMountOverlay((site.LST + 10.5) % 24, -62, "EQ6-R", IsSlewing: false, IsTracking: true, SensorFovDeg: (3.0, 2.0));
        state.Search.InfoPanel = SkyMapInfoPanelData.FromCatalogObject(tucanae, latitude, longitude, Instant, site, null, db);

        try
        {
            var byDay = await FrameWithThePhotoAsync(OneColorPhoto.Color);
            SkyMapNightGpuTests.Count(byDay).Blue.ShouldBeGreaterThan(Width * Height / 2, "by day the sky itself has blue");

            GuiTheme.Apply(UiThemeState.Night, desktopIsDark: true);
            BlueOf(Frame()).ShouldBeEmpty("in the first frame after F12");

            var hue = GuiTheme.NightPalette.Accent;
            var inHue = new ObjectPicture(1, 1, [OneColorPhoto.Color.Red, OneColorPhoto.Color.Green, OneColorPhoto.Color.Blue, 0xFF]).InHue(hue).Rgba;
            var atNight = await FrameWithThePhotoAsync(new RGBAColor32(inHue[0], inHue[1], inHue[2], 0xFF));
            BlueOf(atNight).ShouldBeEmpty("with the photo back in the night's hue");
            var folder = SharedTestData.CreateTempTestOutputDir(nameof(SkyMapTabAtNightGpuTests));
            await File.WriteAllBytesAsync(Path.Combine(folder, "atlas-by-day.png"), PngWriter.Encode(byDay, Width, Height), ct);
            await File.WriteAllBytesAsync(Path.Combine(folder, "atlas-at-night.png"), PngWriter.Encode(atNight, Width, Height), ct);
            output.WriteLine($"{tab.OverlayCounts}; at night {SkyMapNightGpuTests.Count(atNight).Lit} pixels are lit; {folder}");
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            gpu.Invoke(() =>
            {
                gpu.Ctx.ShouldNotBeNull().TryWaitAllFramesIdle("the end of the test");
                tab.Dispose();
                return 0;
            });
        }
    }

    private static int CountOf(byte[] rgba, RGBAColor32 color)
    {
        var count = 0;
        for (var i = 0; i + 3 < rgba.Length; i += 4)
        {
            count += rgba[i] == color.Red && rgba[i + 1] == color.Green && rgba[i + 2] == color.Blue ? 1 : 0;
        }

        return count;
    }

    /// <summary>The colours of a frame that have blue, the commonest first, with how often each is there and where it was met first.</summary>
    private static string BlueOf(byte[] rgba)
    {
        var met = new Dictionary<(byte R, byte G, byte B), (int Count, int First)>();
        for (var i = 0; i + 3 < rgba.Length; i += 4)
        {
            if (rgba[i + 2] > 0)
            {
                var color = (rgba[i], rgba[i + 1], rgba[i + 2]);
                met[color] = met.TryGetValue(color, out var before) ? before with { Count = before.Count + 1 } : (1, i / 4);
            }
        }

        var worst = new List<KeyValuePair<(byte R, byte G, byte B), (int Count, int First)>>(met);
        worst.Sort(static (a, b) => b.Value.Count.CompareTo(a.Value.Count));
        return string.Join(", ", worst.ConvertAll(static c => $"{c.Key} {c.Value.Count} times, first at ({c.Value.First % Width}, {c.Value.First / Width})").GetRange(0, Math.Min(8, worst.Count)));
    }
}
