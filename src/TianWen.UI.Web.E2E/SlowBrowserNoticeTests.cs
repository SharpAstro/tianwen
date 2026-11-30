using System.Collections.Concurrent;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace TianWen.UI.Web.E2E;

/// <summary>
/// The slow-browser notice. Edge runs WebAssembly without its compiler while "Enhance your security on the web" applies
/// to a site, which no page can switch off, and the site then runs ten to twenty times slower; the page says so, with what
/// to change. The AOT build judges by its own catalog load against one reference sort (Planner.razor,
/// <c>JudgeTheCatalogLoadAsync</c>; index.html, <c>tianwenReferenceSortMs</c>) and calls index.html's
/// <c>tianwenShowSlowBrowserNotice</c>, which shows the notice in Edge only. A browser with no WebAssembly at all cannot
/// start .NET, and index.html tells it so by itself.
/// </summary>
/// <remarks>
/// <para>The first two cases run on any build; the second makes Chromium say it is Edge (its user agent), so it needs no
/// Edge. The third needs the AOT build the deploy serves (the interpreted dev build is slow in every browser and never
/// judges) and Edge itself, the one browser with a WebAssembly interpreter to switch to (<c>--js-flags=--wasm-jitless</c>;
/// Playwright's Chromium takes the flag silently and keeps compiling). It runs against a published folder, as the deploy's
/// smoke test does:</para>
/// <code>
/// dotnet publish src/TianWen.UI.Web -c Release -o &lt;out&gt; -p:Lightweight=true -p:RunAOTCompilation=true
/// python -m http.server 8650 --directory &lt;out&gt;/wwwroot
/// TIANWEN_WEB_SMOKE=1 TIANWEN_WEB_BASEURL=http://127.0.0.1:8650/ dotnet test TianWen.UI.Web.E2E --filter FullyQualifiedName~SlowBrowserNoticeTests
/// </code>
/// <para>None of this class runs in CI: pages.yml filters the deploy's smoke step to <see cref="DeployedAtlasSmokeTests"/>
/// and <see cref="RuntimeDeathIsSaidTests"/>, because the Edge case skips on the runner and the gate fails on a skipped
/// case. The deploy gate checks only that the notice stays down in a compiled browser. Run this class by hand when the
/// notice, the judgement or index.html's script changes.</para>
/// <para>That a browser which compiles judges its load "as expected" is the deploy's own check
/// (<see cref="DeployedAtlasSmokeTests"/>), on the build and the runner a false alarm would greet every visitor from.</para>
/// </remarks>
[Collection(TianWenWebCollection.Name)]
public sealed class SlowBrowserNoticeTests(TianWenWebFixture fixture, ITestOutputHelper output)
{
    internal const string EdgeUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36 Edg/142.0.0.0";

    private const float NoticeTimeout = 30_000;
    // An interpreting browser boots the runtime and reads the catalog at a tenth of the speed: 12.6 s for the catalog
    // alone on the development machine.
    private const float InterpretedBootTimeout = 240_000;

    [Fact]
    public async Task ABrowserWithNoWebAssemblyIsToldTheSiteCannotRunAsync()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Args = ["--js-flags=--jitless"] });
        var page = await browser.NewPageAsync();
        await page.GotoAsync(fixture.BaseUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });

        var notice = page.Locator("[data-slow-browser-notice]");
        await Expect(notice).ToBeVisibleAsync(new() { Timeout = NoticeTimeout });
        await Expect(notice).ToContainTextAsync("This browser has WebAssembly switched off, so the site cannot run.");
    }

    [Fact]
    public async Task EdgeIsToldTheMeasuredLoadAndTheDismissalIsKeptWhereAnotherBrowserIsNotToldAsync()
    {
        // Another browser: the setting the notice names is Edge's, so it is not shown.
        var other = await fixture.NewPageAsync();
        try
        {
            await other.GotoAsync(fixture.BaseUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            Assert.False(await other.EvaluateAsync<bool>("() => window.tianwenShowSlowBrowserNotice(19.6, 9.4)"));
            await Expect(other.Locator("[data-slow-browser-notice]")).ToBeHiddenAsync();
        }
        finally
        {
            await other.Context.CloseAsync();
        }

        var context = await fixture.Browser.NewContextAsync(new BrowserNewContextOptions { BaseURL = fixture.BaseUrl, UserAgent = EdgeUserAgent });
        try
        {
            var page = await context.NewPageAsync();
            await page.GotoAsync(fixture.BaseUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            var notice = page.Locator("[data-slow-browser-notice]");
            await Expect(notice).ToBeHiddenAsync();

            // The reference sort answers in milliseconds, under one on any desktop.
            var sortMs = await page.EvaluateAsync<double>("() => window.tianwenReferenceSortMs()");
            output.WriteLine($"reference sort: {sortMs:F2} ms");
            Assert.InRange(sortMs, 0, 50);

            // The call Planner.razor makes after a slow load.
            Assert.True(await page.EvaluateAsync<bool>("() => window.tianwenShowSlowBrowserNotice(19.6, 9.4)"));
            await Expect(notice).ToBeVisibleAsync();
            await Expect(notice).ToContainTextAsync("The star catalog took 20 s to load, 9 times what this computer takes");
            await Expect(notice).ToContainTextAsync("\"Enhance your security on the web\"");

            await notice.Locator("[data-notice-dismiss]").ClickAsync();
            await Expect(notice).ToBeHiddenAsync();

            // Dismissed is remembered in this browser: the next slow load says nothing.
            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            Assert.False(await page.EvaluateAsync<bool>("() => window.tianwenShowSlowBrowserNotice(19.6, 9.4)"));
            await Expect(notice).ToBeHiddenAsync();
        }
        finally
        {
            await context.CloseAsync();
        }
    }

    [Fact]
    public async Task EdgeInterpretingTheDeployedBuildIsToldWhatToChangeAsync()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("TIANWEN_WEB_SMOKE") == "1",
            "needs the AOT build: set TIANWEN_WEB_SMOKE=1 and point TIANWEN_WEB_BASEURL at a published site (see the remarks)");

        using var playwright = await Playwright.CreateAsync();
        IBrowser browser;
        try
        {
            browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Channel = "msedge",
                Args = ["--js-flags=--wasm-jitless"],
            });
        }
        catch (PlaywrightException ex)
        {
            Assert.Skip($"Edge is not installed here, and it is the browser with a WebAssembly interpreter: {ex.Message.Split('\n')[0]}");
            return;
        }

        await using (browser)
        {
            var page = await browser.NewPageAsync();
            var lines = new ConcurrentQueue<string>();
            page.Console += (_, m) =>
            {
                if (m.Text.StartsWith("[tianwen-web]", StringComparison.Ordinal))
                {
                    lines.Enqueue(m.Text);
                }
            };
            await page.GotoAsync(fixture.BaseUrl + "?view=sky", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });

            var notice = page.Locator("[data-slow-browser-notice]");
            try
            {
                await Expect(notice).ToBeVisibleAsync(new() { Timeout = InterpretedBootTimeout });
            }
            finally
            {
                foreach (var line in lines)
                {
                    output.WriteLine(line);
                }
            }
            await Expect(notice).ToContainTextAsync("WebAssembly compiler switched off");
            await Expect(notice).ToContainTextAsync("\"Enhance your security on the web\"");
            Assert.Contains(lines, static l => l.StartsWith("[tianwen-web] catalog load", StringComparison.Ordinal) && l.Contains(", slow (", StringComparison.Ordinal));
        }
    }
}
