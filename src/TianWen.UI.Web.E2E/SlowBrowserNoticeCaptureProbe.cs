using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace TianWen.UI.Web.E2E;

/// <summary>
/// Captures the slow-browser notice over the booted atlas, at a narrow, a wide and a phone width, so it can be LOOKED at
/// (the notice's own tests prove when it shows, not how it looks).
/// </summary>
/// <remarks>
/// <para>The atlas is booted in a browser that compiles WebAssembly, which an interpreting one takes minutes to do, saying
/// it is Edge (the notice shows in Edge only), and the notice is then shown through index.html's own
/// <c>tianwenShowSlowBrowserNotice</c>, the function Planner.razor calls after a slow catalog load, so the text and layout
/// are the ones a visitor gets.</para>
/// <code>
/// TIANWEN_WEB_PROBE=1 TIANWEN_WEB_SHOTS=&lt;folder&gt; \
///   dotnet test TianWen.UI.Web.E2E --filter FullyQualifiedName~SlowBrowserNoticeCaptureProbe
/// </code>
/// </remarks>
[Collection(TianWenWebCollection.Name)]
public sealed class SlowBrowserNoticeCaptureProbe(TianWenWebFixture fixture, ITestOutputHelper output)
{
    private const float BootTimeout = 180_000;

    [Fact]
    public async Task CaptureAsync()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("TIANWEN_WEB_PROBE") == "1",
            "probe: set TIANWEN_WEB_PROBE=1; see the remarks");

        var dir = Environment.GetEnvironmentVariable("TIANWEN_WEB_SHOTS")
            ?? Path.Combine(Path.GetTempPath(), "tianwen-slow-browser-notice-shots");
        Directory.CreateDirectory(dir);

        var context = await fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = fixture.BaseUrl,
            UserAgent = SlowBrowserNoticeTests.EdgeUserAgent,
        });
        var page = await context.NewPageAsync();
        try
        {
            await page.GotoAsync(fixture.BaseUrl + "?view=sky&object=Saturn", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            await Expect(page.Locator(".catalog-loading")).ToHaveCountAsync(0, new() { Timeout = BootTimeout });
            Assert.True(await page.EvaluateAsync<bool>("() => window.tianwenShowSlowBrowserNotice(19.6, 9.4)"));
            await Expect(page.Locator("[data-slow-browser-notice]")).ToBeVisibleAsync();

            foreach (var (name, width, height) in new[] { ("narrow", 1280, 800), ("wide", 2000, 1100), ("phone", 390, 844) })
            {
                await page.SetViewportSizeAsync(width, height);
                // The canvas repaints on its resize event; a page capture (not an element one, which waits for a canvas
                // that never reports "stable") after the notice is laid out at the new width.
                await page.Locator("[data-slow-browser-notice]").BoundingBoxAsync();
                var path = Path.Combine(dir, $"slow-browser-notice-{name}.png");
                await page.ScreenshotAsync(new PageScreenshotOptions { Path = path });
                output.WriteLine($"capture: {path}");
            }
        }
        finally
        {
            await context.CloseAsync();
        }
    }
}
