using System;
using System.IO;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Png;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;
using TianWen.UI.Shared;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The viewer's before / after as the GPU draws it: each half from its own textures and by its own layout, whether the original's textures were moved
/// aside or uploaded once more. <c>ViewerBeforeAfterTests</c> asks the same of the viewer on a stand-in for the card.
/// </summary>
[Collection(GpuCollection.Name)]
public sealed class ViewerBeforeAfterGpuTests(VkViewerGpuFixture gpu, ITestOutputHelper output) : IClassFixture<VkViewerGpuFixture>
{
    private const int Width = VkViewerGpuFixture.Width;
    private const int Height = VkViewerGpuFixture.Height;
    private const int ImageW = 480;
    private const int ImageH = 320;

    [Theory(Timeout = 60_000)]
    [InlineData(SensorType.RGGB, true)]
    [InlineData(SensorType.RGGB, false)]
    [InlineData(SensorType.Color, true)]
    [InlineData(SensorType.Color, false)]
    public async Task EachHalfIsThePictureAsTheViewerDrawsItAlone(SensorType sensor, bool splitIsOnFirst)
    {
        if (!gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available on this host ({gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var original = await DocumentAsync(sensor, warm: true);
        var enhanced = await DocumentAsync(SensorType.Color, warm: false);
        var state = new ViewerState { ShowFileList = false, ShowInfoPanel = false, ShowHistogram = false };
        var viewer = gpu.Invoke(() => new VkImageRenderer(gpu.Renderer.ShouldNotBeNull(), Width, Height)
        {
            FontPath = AppFace.Text, EmojiFontPath = AppFace.Emoji, Bus = new SignalBus(), Offer = ToolbarOffer.FileViewer.With(ToolbarAction.Enhance),
        });
        try
        {
            var before = Look(original);
            if (splitIsOnFirst)
            {
                viewer.Split.Toggle(viewer.Split.HasBefore);
            }

            // What the controller does when an enhance lands.
            state.NotifySourceReplaced();
            state.RetainBeforePixelsRequested = true;
            state.NeedsTextureUpdate = true;
            Look(enhanced);
            if (!splitIsOnFirst)
            {
                viewer.HasBeforeImageTextures.ShouldBeFalse("nobody compares, so the card holds one picture");
                viewer.Split.Toggle(viewer.Split.HasBefore);
            }

            var halves = Look(enhanced);
            var divider = viewer.Split.ResolveDividerX(viewer.HasBeforeImageTextures, 1f).ShouldNotBeNull();
            viewer.Split.Toggle(viewer.Split.HasBefore);
            var after = Look(enhanced);
            viewer.HasBeforeImageTextures.ShouldBeFalse("nobody compares any more");

            var folder = SharedTestData.CreateTempTestOutputDir(nameof(ViewerBeforeAfterGpuTests));
            var name = $"{sensor}-{(splitIsOnFirst ? "moved" : "uploaded")}";
            await File.WriteAllBytesAsync(Path.Combine(folder, name + "-halves.png"), PngWriter.Encode(halves, Width, Height), ct);
            await File.WriteAllBytesAsync(Path.Combine(folder, name + "-before.png"), PngWriter.Encode(before, Width, Height), ct);
            output.WriteLine(folder);

            var picture = viewer.CurrentImageRect;
            MostOff(halves, before, picture, picture.X, divider - 12f).ShouldBe(0, "the left half against the original alone");
            MostOff(halves, after, picture, divider + 12f, picture.X + picture.Width).ShouldBe(0, "the right half against the enhanced picture alone");
            MostOff(before, after, picture, picture.X, picture.X + picture.Width).ShouldBeGreaterThan(40, "the two are different pictures");
        }
        finally
        {
            gpu.Invoke(() =>
            {
                gpu.Ctx.ShouldNotBeNull().TryWaitAllFramesIdle("the end of the test");
                viewer.Dispose();
                return 0;
            });
        }

        // The first frame uploads, the second is the one to look at.
        byte[] Look(AstroImageDocument document)
        {
            Draw(viewer, document, state);
            return Draw(viewer, document, state);
        }
    }

    private byte[] Draw(VkImageRenderer viewer, AstroImageDocument document, ViewerState state) => gpu.Invoke(() =>
    {
        var renderer = gpu.Renderer.ShouldNotBeNull();
        viewer.PrepareFrame(document, state);
        renderer.BeginOffscreenFrame(viewer.CanvasGround).ShouldBeTrue();
        renderer.UsePalette(GuiTheme.Palette);
        viewer.Render(document, state);
        renderer.EndOffscreenFrame();
        return gpu.Ctx.ShouldNotBeNull().ReadbackOffscreenRgba();
    });

    /// <summary>
    /// Dust lanes are darker in both halves, each by the map of its own picture, which the card holds only while somebody asks for it: each half is what the card draws of that picture alone.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task EachHalfHasItsOwnDustLanes()
    {
        if (!gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available on this host ({gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var original = await AstroImageDocument.AdoptImageAsync(DustInARenderTests.Linear(), DebayerAlgorithm.None, cancellationToken: ct);
        var enhanced = await AstroImageDocument.AdoptImageAsync(DustInARenderTests.Linear(lane: 0.85f), DebayerAlgorithm.None, cancellationToken: ct);
        var state = new ViewerState { ShowFileList = false, ShowInfoPanel = false, ShowHistogram = false };
        var viewer = gpu.Invoke(() => new VkImageRenderer(gpu.Renderer.ShouldNotBeNull(), Width, Height)
        {
            FontPath = AppFace.Text, EmojiFontPath = AppFace.Emoji, Bus = new SignalBus(), Offer = ToolbarOffer.FileViewer.With(ToolbarAction.Enhance),
        });
        try
        {
            var plain = await LookAsync(original, 0f);
            var before = await LookAsync(original, 1f);
            var picture = viewer.CurrentImageRect;
            MostOff(plain, before, picture, picture.X, picture.X + picture.Width).ShouldBeGreaterThan(15, "premise: the lanes are darker");
            MostOff(await LookAsync(original, 0f), plain, picture, picture.X, picture.X + picture.Width).ShouldBe(0, "and off they are as they were");

            state.NotifySourceReplaced();
            state.RetainBeforePixelsRequested = true;
            state.NeedsTextureUpdate = true;
            var after = await LookAsync(enhanced, 1f);
            viewer.Split.Toggle(viewer.Split.HasBefore);
            var halves = await LookAsync(enhanced, 1f);

            var divider = viewer.Split.ResolveDividerX(viewer.HasBeforeImageTextures, 1f).ShouldNotBeNull();
            MostOff(before, after, picture, picture.X, divider - 12f).ShouldBeGreaterThan(15, "premise: the two are different pictures");
            MostOff(halves, before, picture, picture.X, divider - 12f).ShouldBe(0, "the left half against the original alone");
            MostOff(halves, after, picture, divider + 12f, picture.X + picture.Width).ShouldBe(0, "the right half against the enhanced picture alone");
        }
        finally
        {
            gpu.Invoke(() =>
            {
                gpu.Ctx.ShouldNotBeNull().TryWaitAllFramesIdle("the end of the test");
                viewer.Dispose();
                return 0;
            });
        }

        // The first frame uploads. Then the lanes are looked for beside the frames, those of the picture on show before those of the other one, and the last frame has both.
        async Task<byte[]> LookAsync(AstroImageDocument document, float amount)
        {
            state.DustAmount = amount;
            for (var search = 0; search < 3; search++)
            {
                Draw(viewer, document, state);
                await viewer.DustSearch.WaitAsync(ct);
            }

            return Draw(viewer, document, state);
        }
    }

    // The largest difference of any colour between two places across the picture, below the strip the halves' names stand in.
    private static int MostOff(byte[] a, byte[] b, RectF32 picture, float from, float to)
    {
        var most = 0;
        for (var y = (int)picture.Y + 60; y < (int)(picture.Y + picture.Height) - 4; y++)
        {
            for (var x = (int)from + 2; x < (int)to - 2; x++)
            {
                for (var c = 0; c < 3; c++)
                {
                    var at = (((y * Width) + x) * 4) + c;
                    most = Math.Max(most, Math.Abs(a[at] - b[at]));
                }
            }
        }
        return most;
    }

    // A patch of light in a sky with grain: warm, as one plane behind a colour pattern or as three, or cool.
    private static Task<AstroImageDocument> DocumentAsync(SensorType sensor, bool warm)
    {
        var random = new Random(warm ? 5 : 6);
        float[] tint = warm ? [1f, 0.5f, 0.3f] : [0.3f, 0.6f, 1f];
        var planes = new float[sensor is SensorType.RGGB ? 1 : 3][,];
        for (var c = 0; c < planes.Length; c++)
        {
            planes[c] = new float[ImageH, ImageW];
        }

        for (var y = 0; y < ImageH; y++)
        {
            for (var x = 0; x < ImageW; x++)
            {
                var (dx, dy) = ((x - (ImageW * 0.4f)) / 90f, (y - (ImageH * 0.5f)) / 60f);
                for (var c = 0; c < planes.Length; c++)
                {
                    var colour = planes.Length == 1 ? (y & 1) + (x & 1) : c;
                    planes[c][y, x] = 0.01f + (0.002f * random.NextSingle()) + (0.05f * tint[colour] * MathF.Exp(-((dx * dx) + (dy * dy))));
                }
            }
        }

        return AstroImageDocument.AdoptImageAsync(new Image(planes, BitDepth.Float32, 1f, 0f, 0f,
            new ImageMeta("synth", DateTimeOffset.UnixEpoch, TimeSpan.Zero, FrameType.Light, "", 0f, 0f, -1, FocuserPositions.None, Filter.None, 1, 1, float.NaN,
                sensor, 0, 0, RowOrder.TopDown, float.NaN, float.NaN)), DebayerAlgorithm.None, cancellationToken: TestContext.Current.CancellationToken);
    }
}
