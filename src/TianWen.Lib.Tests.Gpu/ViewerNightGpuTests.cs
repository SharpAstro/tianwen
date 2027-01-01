using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Png;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing.PolarAlignment;
using TianWen.UI.Abstractions;
using TianWen.UI.Abstractions.Overlays;
using TianWen.UI.Shared;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>Offscreen Vulkan stack for <see cref="ViewerNightGpuTests"/>, the size of an ordinary window.</summary>
public sealed class VkViewerGpuFixture : OffscreenGpuFixtureBase
{
    public const int Width = 1280;
    public const int Height = 800;

    public VkViewerGpuFixture() : base(Width, Height) { }
}

/// <summary>
/// The viewer at night as the GPU draws it: a picture keeps its colours, and nothing round it or over it has blue, the ground beside it, the toolbar's marks, the
/// histogram's curves and the marks of a polar alignment among the rest. <c>WireframeSweepTests.NoScreenSpendsBlueAtNight</c> asks the same of every screen, on a
/// surface that draws neither a histogram nor a line over a picture.
/// </summary>
[Collection(GpuCollection.Name)]
public sealed class ViewerNightGpuTests(VkViewerGpuFixture gpu, ITestOutputHelper output) : IClassFixture<VkViewerGpuFixture>
{
    private const int Width = VkViewerGpuFixture.Width;
    private const int Height = VkViewerGpuFixture.Height;

    private static Task<AstroImageDocument> DocumentAsync(int channels, int width, int height, Func<int, int, int, float> value, WCS? wcs, string name)
    {
        var planes = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            planes[c] = new float[height, width];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    planes[c][y, x] = value(c, x, y);
                }
            }
        }

        var image = new Image([.. planes], BitDepth.Float32, 1f, 0f, 0f,
            new ImageMeta("synth", DateTimeOffset.UnixEpoch, TimeSpan.Zero, FrameType.Light, "", 0f, 0f, -1, FocuserPositions.None, Filter.None, 1, 1, float.NaN,
                channels == 1 ? SensorType.Monochrome : SensorType.Color, 0, 0, RowOrder.TopDown, float.NaN, float.NaN));
        return AstroImageDocument.AdoptImageAsync(image, DebayerAlgorithm.None, wcs, filePath: name, cancellationToken: TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// The viewer's frame by day and, after F12, the next one at night, both kept as pictures under <paramref name="name"/>; where the picture is in it; and the colour the
    /// night gives the histogram's edge.
    /// </summary>
    private async Task<(byte[] ByDay, byte[] AtNight, RectF32 Picture, RGBAColor32 Edge)> FramesAsync(AstroImageDocument document, ViewerState state, Func<WcsAnnotation> annotation, string name, float dpi = 1f)
    {
        var viewer = gpu.Invoke(() => new VkImageRenderer(gpu.Renderer.ShouldNotBeNull(), Width, Height)
        {
            DpiScale = dpi, FontPath = AppFace.Text, EmojiFontPath = AppFace.Emoji, Bus = new SignalBus(), Offer = ToolbarOffer.FileViewer.With(ToolbarAction.Enhance),
        });

        byte[] Frame() => gpu.Invoke(() =>
        {
            var renderer = gpu.Renderer.ShouldNotBeNull();
            viewer.Annotation = annotation();
            viewer.PrepareFrame(document, state);
            renderer.BeginOffscreenFrame(viewer.CanvasGround).ShouldBeTrue();
            renderer.UsePalette(GuiTheme.Palette);
            viewer.Render(document, state);
            renderer.EndOffscreenFrame();
            return gpu.Ctx.ShouldNotBeNull().ReadbackOffscreenRgba();
        });

        try
        {
            Frame(); // the first frame uploads the picture and its histogram
            var byDay = Frame();
            GuiTheme.Apply(UiThemeState.Night, desktopIsDark: true);
            Frame(); // and the first in a palette uploads its symbols (a tick), which are drawn from the next one on
            var atNight = Frame();
            var edge = ViewerTheme.HistogramEdge.ShouldNotBeNull();

            var ct = TestContext.Current.CancellationToken;
            var folder = SharedTestData.CreateTempTestOutputDir(nameof(ViewerNightGpuTests));
            await File.WriteAllBytesAsync(Path.Combine(folder, $"{name}-by-day.png"), PngWriter.Encode(byDay, Width, Height), ct);
            await File.WriteAllBytesAsync(Path.Combine(folder, $"{name}-at-night.png"), PngWriter.Encode(atNight, Width, Height), ct);
            output.WriteLine($"the picture at {viewer.CurrentImageRect}; {folder}");
            return (byDay, atNight, viewer.CurrentImageRect, edge);
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            gpu.Invoke(() =>
            {
                gpu.Ctx.ShouldNotBeNull().TryWaitAllFramesIdle("the end of the test");
                viewer.Dispose();
                return 0;
            });
        }
    }

    /// <summary>
    /// A bluish picture, a level for each channel and a soft bright patch: its histogram is three humps that overlap. And a picture of one channel, with its one curve.
    /// A box in either is black and one is white, which are a column at the very left of the histogram and one at its very right. Neither touches a side of the picture: black there is the empty canvas
    /// round a picture, which no histogram counts.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(3, 1f)]
    [InlineData(1, 1f)]
    [InlineData(3, 1.5f)]
    public async Task NothingRoundAPictureHasBlueAtNight(int channels, float dpi)
    {
        if (!gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available on this host ({gpu.UnavailableReason})");
            return;
        }

        const int imageW = 360, imageH = 240;
        var random = new Random(38);
        var document = await DocumentAsync(channels, imageW, imageH, (c, x, y) =>
        {
            if (x is >= 10 and < imageW - 10 && y is (>= 10 and < 31) or (>= imageH - 31 and < imageH - 10))
            {
                return y < 31 ? 0f : 1f;
            }

            var noise = MathF.Sqrt(-2f * MathF.Log(1f - random.NextSingle())) * MathF.Cos(MathF.Tau * random.NextSingle());
            var (dx, dy) = ((x - (imageW * 0.5f)) / 60f, (y - (imageH * 0.5f)) / 40f);
            return Math.Clamp(0.16f + (0.05f * c) + (0.02f * noise) + ((0.35f - (0.08f * c)) * MathF.Exp(-((dx * dx) + (dy * dy)))), 0f, 1f);
        }, wcs: null, "NGC 7293 Helix.fits");
        var state = new ViewerState { ShowFileList = true, ShowHistogram = true, ShowInfoPanel = true, StretchMode = StretchMode.None, NeedsTextureUpdate = true, ZoomToFit = false, Zoom = 1f };
        state.ImageFileNames.AddRange(["NGC 7293 Helix.fits", "M 31 Andromeda.fits", "IC 1805 Heart.fits"]);

        var (byDay, atNight, picture, edge) = await FramesAsync(document, state, static () => WcsAnnotation.Empty, $"viewer-{channels}-{dpi}", dpi);

        BlueOutside(byDay, picture).Count.ShouldBeGreaterThan(Width * Height / 2, "by day the ground and the panels have blue, or the night below proves nothing");
        var (blue, first) = BlueOutside(atNight, picture);
        blue.ShouldBe(0, first);

        // The histogram's box is as black as the ground at night, so it has an edge: round the box and not on it, where the picture's blacks and whites would be under it.
        var (left, top, right, bottom) = FrameOf(atNight, edge);
        (right - left).ShouldBeGreaterThan(200, "the edge of the histogram");
        var line = (int)MathF.Round(dpi, MidpointRounding.ToEven);
        int LitIn(int x) => Enumerable.Range(top + line, bottom - top + 1 - (2 * line)).Count(y => atNight[((y * Width) + x) * 4] > 60);
        LitIn(left + line).ShouldBeGreaterThan((bottom - top) * 8 / 10, "the column of the picture's blacks, the first inside the edge");
        LitIn(right - line).ShouldBeGreaterThan((bottom - top) * 8 / 10, "the column of its whites, the last inside the edge");
    }

    /// <summary>What is drawn over a picture, on a black one: the grid with its degrees, the stars found with their legend, and the poles, rings and arrow of a polar alignment.</summary>
    [Fact(Timeout = 60_000)]
    public async Task NothingDrawnOverAPictureHasBlueAtNight()
    {
        if (!gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available on this host ({gpu.UnavailableReason})");
            return;
        }

        const int imageW = 640, imageH = 560;
        const double scale = 9.0 / 3600;
        var document = await DocumentAsync(3, imageW, imageH, static (_, _, _) => 0f,
            new WCS(9.0, -89.8) { CRPix1 = (imageW - 1) / 2.0, CRPix2 = (imageH - 1) / 2.0, CD1_1 = -scale, CD1_2 = 0, CD2_1 = 0, CD2_2 = -scale }, "polar.fits");
        document.RecordStars(new StarList([.. Enumerable.Range(1, 8).Select(static i
            => new ImagedStar(HFD: 4f, StarFWHM: 3f, SNR: 50f, Flux: 1000f, XCentroid: 60 + (70 * i), YCentroid: 40 + (i * 97 % 460), Ellipticity: 0f))]));
        var state = new ViewerState
        {
            ShowInfoPanel = true, ShowHistogram = false, StretchMode = StretchMode.None, NeedsTextureUpdate = true, ZoomToFit = false, Zoom = 1f, ShowGrid = true, ShowStarOverlay = true,
        };
        var overlay = new PolarOverlay(TruePoleRaHours: 0, TruePoleDecDeg: -90, RefractedPoleRaHours: 21, RefractedPoleDecDeg: -89.94, AxisRaHours: 6.5, AxisDecDeg: -89.72,
            RingRadiiArcmin: [5f, 15f, 30f], AzErrorArcmin: 9, AltErrorArcmin: 14, Hemisphere: Hemisphere.South,
            CorrectionArrow: new PolarCorrectionArrow(StartRaHours: 11, StartDecDeg: -89.4, EndRaHours: 12.4, EndDecDeg: -89.62), LSTHours: 3);

        var (byDay, atNight, picture, _) = await FramesAsync(document, state, () => PolarAnnotationBuilder.Build(overlay), "over-a-picture");

        // The pole is in the picture, where the grid's meridians used to stand so close that they covered it.
        LitIn(byDay, picture).ShouldBeLessThan(0.15, "most of the picture is seen between the lines");

        BlueOutside(byDay, default).Count.ShouldBeGreaterThan(Width * Height / 2);
        var (blue, first) = BlueOutside(atNight, default);
        blue.ShouldBe(0, first);

        // Each of the four that are told by their colour is there, in the night's.
        var night = SkyMapColors.Night;
        foreach (var (what, color) in new[] { ("the refracted pole", night.PolarRefractedPole), ("the rings", night.PolarRing), ("the axis", night.PolarAxis), ("the arrow", night.PolarCorrection) })
        {
            CountOf(atNight, color).ShouldBeGreaterThan(20, what);
        }
    }

    /// <summary>The part of <paramref name="picture"/>, a black one, that something is drawn over.</summary>
    private static double LitIn(byte[] rgba, RectF32 picture)
    {
        var (lit, all) = (0, 0);
        for (var i = 0; i + 3 < rgba.Length; i += 4)
        {
            if (picture.Contains((i / 4 % Width) + 0.5f, (i / 4 / Width) + 0.5f))
            {
                all++;
                lit += rgba[i] + rgba[i + 1] + rgba[i + 2] > 30 ? 1 : 0;
            }
        }

        return (double)lit / all;
    }

    /// <summary>The frame drawn in <paramref name="color"/>: the longest line of it across the window, and how far down its two ends go on.</summary>
    private static (int Left, int Top, int Right, int Bottom) FrameOf(byte[] rgba, RGBAColor32 color)
    {
        bool Is(int x, int y) => rgba.AsSpan(((y * Width) + x) * 4, 3).SequenceEqual([color.Red, color.Green, color.Blue]);
        var (left, top, right) = (0, 0, 0);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var start = x;
                while (x < Width && Is(x, y))
                {
                    x++;
                }

                if (x - 1 - start > right - left)
                {
                    (left, top, right) = (start, y, x - 1);
                }
            }
        }

        var bottom = top;
        while (bottom + 1 < Height && Is(left, bottom + 1) && Is(right, bottom + 1))
        {
            bottom++;
        }

        return (left, top, right, bottom);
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

    /// <summary>How many pixels outside <paramref name="picture"/> have any blue, and what and where the first of them is.</summary>
    private static (int Count, string First) BlueOutside(byte[] rgba, RectF32 picture)
    {
        var (count, first) = (0, "");
        for (var i = 0; i + 3 < rgba.Length; i += 4)
        {
            var (x, y) = (i / 4 % Width, i / 4 / Width);
            if (rgba[i + 2] > 0 && !picture.Contains(x + 0.5f, y + 0.5f))
            {
                first = count++ == 0 ? $"({rgba[i]}, {rgba[i + 1]}, {rgba[i + 2]}) at {x}, {y}" : first;
            }
        }

        return (count, first);
    }
}
