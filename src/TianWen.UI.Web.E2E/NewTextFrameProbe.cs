using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace TianWen.UI.Web.E2E;

/// <summary>
/// The longest frame when Chinese text arrives that was not drawn before (#3018), typed into the planner's search box, on
/// whatever build <c>TIANWEN_WEB_BASEURL</c> points at. A probe: it prints figures and writes canvas screenshots. See
/// <c>docs/measurements/new-text-frames.md</c>.
/// </summary>
/// <remarks>
/// <para>The site ships only DejaVu Sans and an emoji subset, neither with Chinese, so the probe answers the page's request
/// for <c>Fonts/DejaVuSans.ttf</c> with the font file that <c>TIANWEN_E2E_PAGE_FONT</c> names, and says so in its output.
/// A font that is not the site's own changes the whole page's face for the run; it does not change what is measured, which
/// is making glyphs the atlas does not yet have.</para>
/// <para>Each round replaces the field's value with 40 or 100 characters never drawn before (from U+4E00 on, five code
/// points apart). The field draws every glyph of its value, clipped to the box, so all of them are made. The longest gap
/// between animation frames and the longest <c>long-animation-frame</c> are read over the fill and two seconds after it,
/// long enough for glyphs that a later renderer makes over several frames.</para>
/// </remarks>
[Collection(TianWenWebCollection.Name)]
public sealed class NewTextFrameProbe(TianWenWebFixture fixture, ITestOutputHelper output)
{
    private const int Rounds = 5;
    private const int CodePointStep = 5;
    private const float BootTimeout = 180_000;
    private const float FrameTimeout = 60_000;
    private const int SettleMs = 2_000;
    private const string FontVariable = "TIANWEN_E2E_PAGE_FONT";

    private static readonly int[] Counts = [40, 100];
    private static readonly (int Width, int Height)[] Viewports = [(480, 900), (1600, 1000)];

    private sealed record Rect(double x, double y, double w, double h);
    private sealed record Loaf(double duration);
    private sealed record Recording(double[] stamps, Loaf[] loafs, bool loaf);
    // WaitFrames is -1 on a build whose page reports no waiting characters (WebGl before 3.3).
    private readonly record struct Sample(double GapMs, double LoafMs, double PaintMs, int Frames, int WaitFrames, double CompleteMs);

    private readonly StringBuilder _report = new();
    private int _nextCodePoint = 0x4E00;

    private void Say(string line)
    {
        output.WriteLine(line);
        _report.AppendLine(line);
    }

    [Fact]
    public async Task MeasureAsync()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("TIANWEN_WEB_PROBE") == "1",
            "probe: set TIANWEN_WEB_PROBE=1 (and point TIANWEN_WEB_BASEURL at a published build)");
        var fontPath = Environment.GetEnvironmentVariable(FontVariable);
        Assert.SkipUnless(!string.IsNullOrEmpty(fontPath) && File.Exists(fontPath),
            $"probe: set {FontVariable} to a font file with Chinese characters, such as NotoSansSC-Regular.ttf");
        var font = await File.ReadAllBytesAsync(fontPath!, TestContext.Current.CancellationToken);

        var folder = OutputFolder();
        Say($"[newtext] {fixture.BaseUrl}; the page's Fonts/DejaVuSans.ttf is answered with {Path.GetFileName(fontPath)}");

        foreach (var (width, height) in Viewports)
        {
            await MeasureViewportAsync(width, height, font, folder);
        }

        await File.WriteAllTextAsync(Path.Combine(folder, "web-report.txt"), _report.ToString(), TestContext.Current.CancellationToken);
        Say($"[newtext] screenshots and report in {folder}");
    }

    /// <summary>
    /// What a first load costs with the site's own font, and whether any frame of it showed text with characters still to
    /// come (#3018: <c>RequestFrame</c> is set only after the loaded page was painted whole, so there must be none). Then
    /// the frames that wait when the other view is opened for the first time.
    /// </summary>
    [Fact]
    public async Task MeasureLoadAsync()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("TIANWEN_WEB_PROBE") == "1",
            "probe: set TIANWEN_WEB_PROBE=1 (and point TIANWEN_WEB_BASEURL at a published build)");
        var folder = OutputFolder();
        Say($"[load] {fixture.BaseUrl}; the site's own font");

        foreach (var (width, height) in Viewports)
        {
            foreach (var (name, query, other) in new[] { ("planner", "?e2e=1", "sky"), ("sky", "?view=sky&e2e=1", "planner") })
            {
                await MeasureLoadOfAsync(width, height, name, query, other, folder);
            }
        }

        await File.WriteAllTextAsync(Path.Combine(folder, "web-load-report.txt"), _report.ToString(), TestContext.Current.CancellationToken);
    }

    private async Task MeasureLoadOfAsync(int width, int height, string view, string query, string other, string folder)
    {
        for (var round = 0; round < Rounds; round++)
        {
            // A context of its own each time: nothing cached, so every load is a first load with an empty atlas.
            await using var context = await NewContextAsync(width, height);
            var page = await context.NewPageAsync();
            var loading = Stopwatch.StartNew();
            await page.GotoAsync(fixture.BaseUrl + query, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            await Expect(page.Locator($"[data-view={view}]")).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("\\bactive\\b"), new() { Timeout = BootTimeout });
            await Expect(page.Locator(".catalog-loading")).ToHaveCountAsync(0, new() { Timeout = BootTimeout });
            var loadedMs = loading.Elapsed.TotalMilliseconds;
            if (round == 0)
            {
                await page.Locator("#planner").ScreenshotAsync(new LocatorScreenshotOptions { Path = Path.Combine(folder, $"web-load-{view}-{width}.png") });
            }

            await page.WaitForTimeoutAsync(SettleMs);
            var loaded = await StatsAsync(page);
            await page.Locator($"[data-view={other}]").ClickAsync();
            await page.WaitForTimeoutAsync(SettleMs);
            var switched = await StatsAsync(page);

            var waitedLoading = WaitFrames(loaded);
            Say($"[load] {width} x {height}, {view}, load {round + 1}: loaded after {Ms(loadedMs)} ms, {loaded.GetProperty("frames").GetInt32()} frames, " +
                $"{Ms(loaded.GetProperty("renderMs").GetDouble())} ms of paint, {waitedLoading} frames with characters waiting; " +
                $"first switch to {other}: {(waitedLoading < 0 ? -1 : WaitFrames(switched) - waitedLoading)} frames with characters waiting " +
                $"(-1: the page reports none)");
        }

        static int WaitFrames(JsonElement stats) => stats.TryGetProperty("glyphWaitFrames", out var waited) ? waited.GetInt32() : -1;
    }

    private static string OutputFolder()
    {
        var folder = Environment.GetEnvironmentVariable("TIANWEN_PROBE_OUTPUT") is { Length: > 0 } named
            ? named
            : Path.Combine(AppContext.BaseDirectory, "new-text-frames");
        Directory.CreateDirectory(folder);
        return folder;
    }

    private Task<IBrowserContext> NewContextAsync(int width, int height) => fixture.Browser.NewContextAsync(new BrowserNewContextOptions
    {
        ViewportSize = new ViewportSize { Width = width, Height = height },
        Permissions = ["geolocation"],
        Geolocation = new Geolocation { Latitude = 47.5f, Longitude = 11.0f },
        ServiceWorkers = ServiceWorkerPolicy.Block,
    });

    private async Task MeasureViewportAsync(int width, int height, byte[] font, string folder)
    {
        await using var context = await NewContextAsync(width, height);
        var fontRequests = 0;
        await context.RouteAsync("**/Fonts/DejaVuSans.ttf", route =>
        {
            Interlocked.Increment(ref fontRequests);
            return route.FulfillAsync(new RouteFulfillOptions { BodyBytes = font, ContentType = "font/ttf" });
        });

        var page = await context.NewPageAsync();
        await page.GotoAsync(fixture.BaseUrl + "?e2e=1", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await Expect(page.Locator("[data-view=planner]")).ToBeVisibleAsync(new() { Timeout = BootTimeout });
        await Expect(page.Locator(".catalog-loading")).ToHaveCountAsync(0, new() { Timeout = BootTimeout });
        await page.EvaluateAsync(FrameHitchProbe.RecorderScript);
        Assert.True(fontRequests > 0, "the page never asked for Fonts/DejaVuSans.ttf, so it did not draw with the probe's face");

        var canvas = page.Locator("#planner");
        var input = page.Locator(".canvas-text-input");
        var search = await RectAsync(page, "getPlannerSearchRect()");
        await canvas.ClickAsync(new LocatorClickOptions { Position = new Position { X = (float)(search.x + (search.w / 2)), Y = (float)(search.y + (search.h / 2)) } });
        await Expect(input).ToBeVisibleAsync(new() { Timeout = BootTimeout });

        // Not counted: the autocomplete cache of the first query, the face's first Chinese characters and the first run of the
        // code that is measured.
        await input.PressSequentiallyAsync("M42");
        await RectAsync(page, "getPlannerSuggestionRect(0)");
        await input.FillAsync("\u9A6C\u9E1F\u9F99\u98CE");
        await page.WaitForTimeoutAsync(SettleMs);
        await input.FillAsync("");
        await page.WaitForTimeoutAsync(SettleMs);

        var samples = Counts.Select(_ => new List<Sample>(Rounds)).ToArray();
        for (var round = 0; round < Rounds; round++)
        {
            for (var i = 0; i < Counts.Length; i++)
            {
                var text = NewText(Counts[i]);
                samples[i].Add(await FillAndRecordAsync(page, input, text));
                await input.FillAsync("");
                await page.WaitForTimeoutAsync(500);
            }
        }

        var userAgent = await page.EvaluateAsync<string>("() => navigator.userAgent");
        Say($"[newtext] viewport {width} x {height}; {userAgent}");
        for (var i = 0; i < Counts.Length; i++)
        {
            var gaps = samples[i].Select(static s => s.GapMs).Order().ToArray();
            var loafs = samples[i].Select(static s => s.LoafMs).Order().ToArray();
            var paints = samples[i].Select(static s => s.PaintMs).Order().ToArray();
            var complete = samples[i].Select(static s => s.CompleteMs).Order().ToArray();
            var waits = samples[i].Select(static s => s.WaitFrames).Order().ToArray();
            Say($"[newtext] {Counts[i]} new characters: frames that left a character waiting median {waits[Rounds / 2]}, worst {waits[^1]} (-1: the page reports none); " +
                $"all drawn after median {Ms(complete[Rounds / 2])} ms, worst {Ms(complete[^1])} ms");
            Say($"[newtext] {Counts[i]} new characters, {Rounds} rounds: longest gap between animation frames median {Ms(gaps[Rounds / 2])} ms, worst {Ms(gaps[^1])} ms; " +
                $"longest long-animation-frame median {Loafs(loafs[Rounds / 2])}, worst {Loafs(loafs[^1])}; " +
                $"app paint time over the round median {Ms(paints[Rounds / 2])} ms, worst {Ms(paints[^1])} ms (gaps every round: {string.Join(", ", samples[i].Select(s => Ms(s.GapMs)))} ms)");
        }

        // The picture: 100 new characters in the field, the DOM input made transparent (not hidden, which would blur it and
        // change what the canvas draws) so that the canvas's own glyphs are what is seen.
        await page.EvaluateAsync("() => { document.querySelector('.canvas-text-input').style.opacity = '0'; }");
        var painted = (await StatsAsync(page)).GetProperty("frames").GetInt32();
        await input.FillAsync(NewText(100));
        await page.WaitForFunctionAsync(RenderStatsWait.Script($"s.frames > {painted}", "true"), null,
            new PageWaitForFunctionOptions { Timeout = FrameTimeout });
        await canvas.ScreenshotAsync(new LocatorScreenshotOptions { Path = Path.Combine(folder, $"web-{width}-arriving.png") });
        await WaitForCompleteAsync(page, painted);
        await page.WaitForTimeoutAsync(SettleMs);
        Assert.False((await StatsAsync(page)).TryGetProperty("glyphsWaiting", out var waiting) && waiting.GetBoolean(),
            "characters were still waiting after the settle");
        await canvas.ScreenshotAsync(new LocatorScreenshotOptions { Path = Path.Combine(folder, $"web-{width}.png") });
    }

    private async Task<Sample> FillAndRecordAsync(IPage page, ILocator input, string text)
    {
        var before = await StatsAsync(page);
        await page.EvaluateAsync("() => window.__hitch.start()");
        // Two frames on the record before the fill: a fill that blocks the main thread would else fall between start() and
        // the first stamp, and the gap it makes would not be seen.
        await page.EvaluateAsync("() => new Promise(r => requestAnimationFrame(() => requestAnimationFrame(() => r())))");
        var filled = Stopwatch.StartNew();
        await input.FillAsync(text);
        await WaitForCompleteAsync(page, before.GetProperty("frames").GetInt32());
        var completeMs = filled.Elapsed.TotalMilliseconds;
        await page.WaitForTimeoutAsync(SettleMs);
        var recording = JsonSerializer.Deserialize<Recording>(await page.EvaluateAsync<string>("() => window.__hitch.stop()"))
            ?? throw new InvalidOperationException("the recorder answered nothing");
        var after = await StatsAsync(page);

        var longestGap = 0.0;
        for (var i = 1; i < recording.stamps.Length; i++)
        {
            longestGap = Math.Max(longestGap, recording.stamps[i] - recording.stamps[i - 1]);
        }

        // NaN is a browser with no long-animation-frame entries at all, zero one that saw no frame over 50 ms.
        var longestLoaf = !recording.loaf ? double.NaN : recording.loafs.Length == 0 ? 0 : recording.loafs.Max(static l => l.duration);
        return new Sample(longestGap, longestLoaf,
            after.GetProperty("renderMs").GetDouble() - before.GetProperty("renderMs").GetDouble(),
            after.GetProperty("frames").GetInt32() - before.GetProperty("frames").GetInt32(),
            after.TryGetProperty("glyphWaitFrames", out var waited) ? waited.GetInt32() - before.GetProperty("glyphWaitFrames").GetInt32() : -1,
            completeMs);
    }

    // Waits for a frame painted after `painted` that left no character waiting. A page that reports no such thing
    // (WebGl before 3.3) draws every character in the one frame, so its first new frame is the complete one.
    private static Task WaitForCompleteAsync(IPage page, int painted)
        => page.WaitForFunctionAsync(RenderStatsWait.Script($"s.frames > {painted} && !s.glyphsWaiting", "true"), null,
            new PageWaitForFunctionOptions { Timeout = FrameTimeout });

    private string NewText(int count)
    {
        var text = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            text.Append((char)_nextCodePoint);
            _nextCodePoint += CodePointStep;
        }

        return text.ToString();
    }

    private static string Ms(double ms) => ms.ToString("F1", CultureInfo.InvariantCulture);

    private static string Loafs(double ms) => double.IsNaN(ms) ? "not reported" : ms == 0 ? "none over 50 ms" : $"{Ms(ms)} ms";

    private static async Task<JsonElement> StatsAsync(IPage page)
        => JsonDocument.Parse(await page.EvaluateAsync<string>("async () => await window.__tianwenTest.getRenderStats()")).RootElement;

    // Waits for a ?e2e=1 rect hook to answer a rect: a canvas repaint has no DOM event to wait on.
    private static async Task<Rect> RectAsync(IPage page, string call)
    {
        var script = "() => { const t = window.__tianwenTest; if (!t) return false; "
            + "if (!window.__rectInFlight) { window.__rectInFlight = true; "
            + $"t.{call}.then(j => {{ window.__rect = j; }}).finally(() => {{ window.__rectInFlight = false; }}); }} "
            + "const r = window.__rect; if (!r || r === 'null') return false; const o = JSON.parse(r); return o.w > 0 && o.h > 0 ? r : false; }";
        await page.EvaluateAsync("() => { window.__rect = null; }");
        var handle = await page.WaitForFunctionAsync(script, null, new PageWaitForFunctionOptions { Timeout = FrameTimeout });
        return JsonSerializer.Deserialize<Rect>(await handle.JsonValueAsync<string>())
            ?? throw new InvalidOperationException($"{call} answered no rect");
    }
}
