using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SdlVulkan.Renderer;
using SharpAstro.Png;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Vortice.Vulkan;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>Offscreen Vulkan stack for <see cref="NewTextFrameProbe"/>, the size of a wide window.</summary>
public sealed class VkNewTextGpuFixture : OffscreenGpuFixtureBase
{
    public const int Width = 1400;
    public const int Height = 900;

    public VkNewTextGpuFixture() : base(Width, Height) { }
}

/// <summary>
/// The longest frame when Chinese text arrives that was not drawn before (#3018), on the Notifications tab, whose
/// messages are text from elsewhere, and the managed memory the first Chinese character costs. A probe: it prints
/// figures and writes captures, and asserts only that the text is there to be drawn. Run it with
/// <c>TIANWEN_FRAME_PROBE=1</c>; <c>TIANWEN_PROBE_OUTPUT</c> names a folder for the captures and the report, else they
/// go to the test output folder. See <c>docs/measurements/new-text-frames.md</c>.
/// </summary>
/// <remarks>
/// The renderer keeps no disk cache of glyphs, so a character not yet drawn in this process has to be made.
/// The frame timed is from <see cref="VkRenderer.BeginOffscreenFrame"/> to <see cref="VkRenderer.EndOffscreenFrame"/>.
/// </remarks>
[Collection(GpuCollection.Name)]
public sealed class NewTextFrameProbe(VkNewTextGpuFixture gpu, ITestOutputHelper output) : IClassFixture<VkNewTextGpuFixture>
{
    private const int Rounds = 5;
    private const int CharactersPerMessage = 20;

    /// <summary>The distance in code points from one new character to the next, from U+4E00 on.</summary>
    private const int CodePointStep = 5;

    private const int MaxFramesPerText = 600;
    private const int FrameIntervalMs = 16;

    private static readonly int[] Counts = [40, 100];
    private static readonly DateTimeOffset Instant = new DateTimeOffset(2026, 12, 28, 20, 0, 0, TimeSpan.Zero);

    private readonly StringBuilder _report = new StringBuilder();
    private int _nextCodePoint = 0x4E00;

    /// <summary>One text's run: its longest frame and the frames until the atlas had nothing left to upload.</summary>
    private readonly record struct Sample(double LongestMs, int Frames);

    private void Say(string line)
    {
        output.WriteLine(line);
        _report.AppendLine(line);
    }

    [Fact(Timeout = 300_000)]
    public async Task WhatNewChineseTextCosts()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable(SkyMapPanCostProbe.Variable) == "1",
            $"{SkyMapPanCostProbe.Variable} is not 1 (a probe that prints what a frame costs)");
        if (!gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available on this host ({gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var folder = Environment.GetEnvironmentVariable("TIANWEN_PROBE_OUTPUT") is { Length: > 0 } named
            ? Directory.CreateDirectory(named).FullName
            : SharedTestData.CreateTempTestOutputDir(nameof(NewTextFrameProbe));

        // A chain of this test's own, not BundledFonts.Resolve()'s cached one, so no earlier test has already loaded a
        // script face through it.
        var resolver = FontFallbackResolver.FromRoles(AppFace.Text, emojiFontPath: AppFace.Emoji,
            scriptFontPaths: FontResolver.ResolveSystemScriptFonts());

        var view = new ViewContexts().Local;
        var tab = gpu.Invoke(() =>
        {
            var renderer = gpu.Renderer.ShouldNotBeNull();
            // A window makes new glyphs in the background; an off-screen target makes them at once by default, which would
            // measure the old behaviour.
            renderer.RasterizeGlyphsInBackground = true;
            return new NotificationsTab<VulkanContext>(renderer)
            {
                DpiScale = 1f, FontPath = AppFace.Text, FontFallback = resolver, Bus = new SignalBus(),
            };
        });

        Say($"SharpAstro.DIR {VersionOf(typeof(FontFallbackResolver))}, SharpAstro.SdlVulkan {VersionOf(typeof(VkRenderer))}, " +
            $"{VkNewTextGpuFixture.Width} x {VkNewTextGpuFixture.Height}");

        // Not counted: the face, the first run of the code that is measured, and the Latin glyphs of the rest of the tab.
        _ = Draw(tab, view, App(["The quick brown fox jumps over the lazy dog. 0123456789"]), VkNewTextGpuFixture.Width);

        // The first Chinese character: looking it up opens the script face, drawing it makes the first glyph.
        var before = GC.GetTotalMemory(forceFullCollection: true);
        var first = new Rune(NextCodePoint());
        var face = resolver.TryResolveFont(first);
        if (face is null)
        {
            Assert.Skip("This machine has no face with Chinese characters, so there is nothing to measure.");
            return;
        }

        var firstDraw = Draw(tab, view, App([first.ToString()]), VkNewTextGpuFixture.Width);
        var after = GC.GetTotalMemory(forceFullCollection: true);
        Say($"Chinese face: {Path.GetFileName(face)}");
        Say($"first Chinese character: managed memory {Mb(before)} MB before, {Mb(after)} MB after, {Mb(after - before)} MB more; " +
            $"longest frame {Ms(firstDraw.LongestMs)} ms, {firstDraw.Frames} frame(s)");

        var samples = Counts.Select(_ => new List<Sample>(Rounds)).ToArray();
        for (var round = 0; round < Rounds; round++)
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < Counts.Length; i++)
            {
                var app = App(NewMessages(Counts[i]));
                samples[i].Add(Draw(tab, view, app, VkNewTextGpuFixture.Width));
            }
        }

        for (var i = 0; i < Counts.Length; i++)
        {
            var longest = samples[i].Select(static s => s.LongestMs).Order().ToArray();
            var frames = samples[i].Select(static s => s.Frames).Order().ToArray();
            Say($"{Counts[i]} new characters, {Rounds} rounds: longest frame median {Ms(longest[Rounds / 2])} ms, worst {Ms(longest[^1])} ms; " +
                $"frames until FontAtlasDirty is false median {frames[Rounds / 2]}, worst {frames[^1]} (every round: {string.Join(", ", samples[i].Select(s => Ms(s.LongestMs)))} ms)");
        }

        // Captures: the frame in which the text arrives and the finished one, at a narrow and a wide width. New characters
        // for each, so the arrival frame is a first draw here too.
        foreach (var width in new[] { 760, VkNewTextGpuFixture.Width })
        {
            var app = App(NewMessages(100));
            var arriving = gpu.Invoke(() =>
            {
                RenderFrame(tab, view, app, width);
                return gpu.Ctx.ShouldNotBeNull().ReadbackOffscreenRgba();
            });
            Draw(tab, view, app, width);
            var finished = gpu.Invoke(() => gpu.Ctx.ShouldNotBeNull().ReadbackOffscreenRgba());

            foreach (var (name, rgba) in new[] { ("arriving", arriving), ("finished", finished) })
            {
                var cut = OffscreenGpuFixtureBase.ExtractSubRect(rgba, VkNewTextGpuFixture.Width, width, VkNewTextGpuFixture.Height);
                await File.WriteAllBytesAsync(Path.Combine(folder, $"desktop-{width}-{name}.png"),
                    PngWriter.Encode(cut, width, VkNewTextGpuFixture.Height), ct);
            }
        }

        await File.WriteAllTextAsync(Path.Combine(folder, "desktop-report.txt"), _report.ToString(), ct);
        Say($"captures and report in {folder}");
    }

    /// <summary>An app whose notifications are the given messages, newest last.</summary>
    private static GuiAppState App(IEnumerable<string> messages)
    {
        var app = new GuiAppState();
        var at = Instant;
        foreach (var message in messages)
        {
            app.AppendNotification(at = at.AddSeconds(1), NotificationSeverity.Info, message);
        }

        return app;
    }

    private int NextCodePoint()
    {
        var codePoint = _nextCodePoint;
        _nextCodePoint += CodePointStep;
        return codePoint;
    }

    private List<string> NewMessages(int count)
    {
        var messages = new List<string>();
        var text = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            text.Append((char)NextCodePoint());
            if (text.Length == CharactersPerMessage || i == count - 1)
            {
                messages.Add(text.ToString());
                text.Clear();
            }
        }

        return messages;
    }

    private void RenderFrame(NotificationsTab<VulkanContext> tab, ViewContext view, GuiAppState app, int width)
    {
        var renderer = gpu.Renderer.ShouldNotBeNull();
        renderer.BeginOffscreenFrame(GuiTheme.Palette.ContentBg).ShouldBeTrue();
        renderer.UsePalette(GuiTheme.Palette);
        tab.Render(app, view, new RectF32(0, 0, width, VkNewTextGpuFixture.Height));
        renderer.EndOffscreenFrame();
    }

    /// <summary>Draws frames until the atlas has nothing left to upload, and keeps the longest.</summary>
    private Sample Draw(NotificationsTab<VulkanContext> tab, ViewContext view, GuiAppState app, int width) => gpu.Invoke(() =>
    {
        var longest = 0.0;
        var frames = 0;
        do
        {
            var mark = Stopwatch.GetTimestamp();
            RenderFrame(tab, view, app, width);
            longest = Math.Max(longest, Stopwatch.GetElapsedTime(mark).TotalMilliseconds);
            frames++;
            if (!gpu.Renderer.ShouldNotBeNull().FontAtlasDirty)
            {
                break;
            }

            // As a window's loop draws at the screen's rate while glyphs are made on other threads; not part of a frame's time.
            Thread.Sleep(FrameIntervalMs);
        }
        while (frames < MaxFramesPerText);

        gpu.Renderer.ShouldNotBeNull().FontAtlasDirty.ShouldBeFalse($"the text was not complete after {MaxFramesPerText} frames");
        return new Sample(longest, frames);
    });

    private static string Ms(double ms) => ms.ToString("F1", CultureInfo.InvariantCulture);

    private static string Mb(long bytes) => (bytes / (1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture);

    private static string VersionOf(Type type)
        => type.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
}
