using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace TianWen.UI.Web.E2E;

/// <summary>
/// The deploy's own check that the published site works: the Sky Atlas opens, loads its star catalog and builds the star
/// buffer, and the WebAssembly runtime never traps on the way. #2598: a deploy that loaded everything else and then
/// trapped ("function signature mismatch") was served for days, because nothing in the deploy opened the atlas and
/// waited for its stars, and the trap only happens on the AOT build the deploy makes.
/// </summary>
/// <remarks>
/// <para>Gated on <c>TIANWEN_WEB_SMOKE=1</c>, which <c>.github/workflows/pages.yml</c> sets after it publishes, with
/// <c>TIANWEN_WEB_BASEURL</c> at the published folder served locally. It needs the baked star catalog (<c>tyc2/</c>),
/// which a dev server does not have, so it does not run in a plain local run of this suite.</para>
/// <para>Both links open the atlas. The first has an object selected, which draws the object panel on the first
/// frame: that panel's key is what trapped in #2598.</para>
/// <para>Each also checks things only the published build can show: the slow-browser notice stays down in a browser
/// that compiles WebAssembly (only the AOT build judges its catalog load), the sky is drawn before tonight's best is
/// worked out, the star cross-references need no unpacking, and a file named by its content is taken from the browser's
/// cache whatever its age (only the published files have such names).</para>
/// </remarks>
[Collection(TianWenWebCollection.Name)]
public sealed partial class DeployedAtlasSmokeTests(TianWenWebFixture fixture, ITestOutputHelper output)
{
    private const int LoadTimeoutMs = 180_000;

    [GeneratedRegex(@"\.[a-z0-9]{10}\.[a-z]+$")]
    private static partial Regex NamedByItsContent { get; }

    [Theory]
    [InlineData("?view=sky&object=HD%201273")]
    [InlineData("?view=sky")]
    public async Task TheAtlasBuildsItsStarsWithNoRuntimeErrorAsync(string query)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("TIANWEN_WEB_SMOKE") == "1",
            "the deploy's smoke check: set TIANWEN_WEB_SMOKE=1 and point TIANWEN_WEB_BASEURL at a published site with tyc2/ baked");

        var page = await fixture.NewPageAsync();
        try
        {
            var lines = new ConcurrentQueue<string>();
            var errors = new ConcurrentQueue<string>();
            var clock = Stopwatch.StartNew();
            page.Console += (_, m) =>
            {
                var line = $"{clock.Elapsed.TotalSeconds,6:F1}s {m.Type}: {m.Text}";
                lines.Enqueue(line);
                // Only runtime death fails the deploy. A console error about a third-party fetch (the MAST planet maps, the
                // Open-Meteo forecast) is printed above and not counted: an outage or a 429 there is not this site's fault.
                if (m.Type == "error" && IsRuntimeDeath(m.Text))
                {
                    errors.Enqueue(line);
                }
            };
            page.Response += (_, r) =>
            {
                if (r.Status >= 400 && IsSameOrigin(r.Url))
                {
                    var line = $"{clock.Elapsed.TotalSeconds,6:F1}s same-origin response {r.Status}: {r.Url}";
                    lines.Enqueue(line);
                    errors.Enqueue(line);
                }
            };
            page.RequestFailed += (_, r) =>
            {
                if (IsSameOrigin(r.Url))
                {
                    var line = $"{clock.Elapsed.TotalSeconds,6:F1}s same-origin request failed: {r.Url} {r.Failure}";
                    lines.Enqueue(line);
                    errors.Enqueue(line);
                }
            };
            page.PageError += (_, e) =>
            {
                var line = $"{clock.Elapsed.TotalSeconds,6:F1}s page error: {e}";
                lines.Enqueue(line);
                errors.Enqueue(line);
            };

            // A trap's stack, frame by frame, into the console the failure prints: on a build that keeps the wasm
            // function names (WasmNativeStrip=false) it names the call that failed.
            await page.AddInitScriptAsync("""
                window.addEventListener('error', e => console.log('[stack] ' + (e.error && e.error.stack ? e.error.stack : e.message)));
                """);

            // Every fetch, as "<cache mode> <path>": what the page lets the browser answer from its cache.
            await page.AddInitScriptAsync("""
                window.__asked = [];
                const fetched = window.fetch;
                window.fetch = (what, how) => {
                    const url = new URL(what && what.url ? what.url : what, document.baseURI);
                    window.__asked.push((how && how.cache || 'default') + ' ' + url.pathname);
                    return fetched(what, how);
                };
                """);

            var scripts = new ConcurrentQueue<string>();
            page.Request += (_, request) =>
            {
                if (new Uri(request.Url).AbsolutePath.EndsWith(".js", StringComparison.Ordinal))
                {
                    scripts.Enqueue(request.Url);
                }
            };

            await page.GotoAsync(fixture.BaseUrl + query, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            await Expect(page.Locator("[data-view=sky]")).ToBeVisibleAsync(new() { Timeout = LoadTimeoutMs });

            var outcome = "the star buffer was not built within the bound";
            while (clock.ElapsedMilliseconds < LoadTimeoutMs)
            {
                if (!errors.IsEmpty)
                {
                    // Let the rest of the error's lines arrive before they are printed.
                    await Task.Delay(1_000, TestContext.Current.CancellationToken);
                    outcome = "the page logged an error";
                    break;
                }

                // The app says when the star buffer is built: "tyc2 pack" on the member path the deploy serves, "tyc2
                // flatten" on the whole-catalog fallback.
                if (lines.Any(static l => l.Contains("tyc2 pack", StringComparison.Ordinal) || l.Contains("tyc2 flatten", StringComparison.Ordinal)))
                {
                    outcome = "built";
                    break;
                }

                await Task.Delay(100, TestContext.Current.CancellationToken);
            }

            output.WriteLine($"{fixture.BaseUrl}{query}: {outcome} after {clock.Elapsed.TotalSeconds:F1} s");
            foreach (var line in lines)
            {
                output.WriteLine(line);
            }

            Assert.True(outcome == "built", $"{query}: {outcome}\n{string.Join('\n', lines)}");

            // The overlay comes down once the stars are in.
            await Expect(page.Locator("[data-atlas-loading]")).ToHaveCountAsync(0, new() { Timeout = 30_000 });

            // The deploy's browser compiles WebAssembly, so the page judges its catalog load against this computer's
            // reference sort "as expected" (the judgement runs in every browser; only the notice is Edge's), and no notice
            // shows: a false alarm on this build would greet every visitor.
            var judged = lines.FirstOrDefault(static l => l.Contains("[tianwen-web] catalog load", StringComparison.Ordinal));
            Assert.True(judged is not null && judged.Contains(", as expected (", StringComparison.Ordinal),
                $"{query}: the catalog load was not judged as expected: {judged ?? "(no judgement logged)"}");
            await Expect(page.Locator("[data-slow-browser-notice]")).ToBeHiddenAsync();

            // The published assembly carries the star cross-references expanded. Packed, they are unpacked at every load on
            // the one thread the page has, which is how this build alone was for four months: only the phase's name shows it.
            var phases = lines.FirstOrDefault(static l => l.Contains("[tianwen-web] catalog phases", StringComparison.Ordinal));
            Assert.True(phases is not null && phases.Contains("tycho2-cross-ref-join", StringComparison.Ordinal)
                    && !phases.Contains(":packed", StringComparison.Ordinal),
                $"{query}: the catalog load unpacked the star cross-references: {phases ?? "(no phases logged)"}");

            // The host says ten minutes of everything and gives an unchanged file another ETag from one answer to the next, so
            // what the browser may keep is for the page to say: a name with the content's hash in it, for good.
            var asked = await page.EvaluateAsync<string[]>("() => window.__asked");
            var kept = asked.Where(static a => NamedByItsContent.IsMatch(a)).ToArray();
            Assert.Contains(kept, static a => a.Contains("/_framework/TianWen.Lib.", StringComparison.Ordinal));
            Assert.Contains(kept, static a => a.Contains("/data/NGC.gs.", StringComparison.Ordinal));
            Assert.Contains(kept, static a => a.Contains("/data/milkyway.", StringComparison.Ordinal));
            Assert.Contains(kept, static a => a.Contains("/data/planet-textures.", StringComparison.Ordinal));
            Assert.All(kept, static a => Assert.StartsWith("force-cache ", a, StringComparison.Ordinal));
            Assert.Contains(asked, static a => a.StartsWith("no-cache ", StringComparison.Ordinal) && a.EndsWith("/data/index.txt", StringComparison.Ordinal));

            // A script asked for ahead by another address than the one it is then imported by (the library's version is in its
            // query) is fetched twice, and nothing is gained. By the same address the browser fetches it once, however often
            // it is asked for.
            var addresses = scripts.Distinct(StringComparer.Ordinal).ToLookup(static url => new Uri(url).AbsolutePath);
            Assert.Contains(addresses, static script => script.Key.EndsWith("/webgl-renderer.js", StringComparison.Ordinal));
            Assert.All(addresses, static script => Assert.Single(script));

            // A sky link draws the sky before tonight's best is worked out: the boot paints between the catalog and the
            // planner's list, which in a browser that interprets WebAssembly takes about 25 s.
            // The boot logs "sky first frame presented" right after the frame it paints between the two, and nothing else
            // logs it: "sky geometry built" would not do, since any queued repaint builds the geometry once the catalog is
            // in, so it passes on a boot that paints nothing first. Both lines must be there, the frame first.
            var planClock = Stopwatch.StartNew();
            while (planClock.ElapsedMilliseconds < 120_000
                && !lines.Any(static l => l.Contains("tonight's best (", StringComparison.Ordinal)))
            {
                await Task.Delay(200, TestContext.Current.CancellationToken);
            }

            var said = lines.ToList();
            var frameAt = said.FindIndex(static l => l.Contains("sky first frame presented", StringComparison.Ordinal));
            var planAt = said.FindIndex(static l => l.Contains("tonight's best (", StringComparison.Ordinal));
            Assert.True(frameAt >= 0 && planAt >= 0 && frameAt < planAt,
                $"{query}: the sky's first frame was not presented before tonight's best was worked out\n{string.Join('\n', said)}");

            // An error that arrived after the star buffer was built counts too.
            Assert.True(errors.IsEmpty, $"{query}: an error after the star buffer was built\n{string.Join('\n', errors)}");
        }
        finally
        {
            // Closed on every path: a page left running would starve the next case's boot (see WarmPageAsync).
            await page.Context.CloseAsync();
        }
    }

    private bool IsSameOrigin(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && Uri.TryCreate(fixture.BaseUrl, UriKind.Absolute, out var b)
        && u.Scheme == b.Scheme && u.Host == b.Host && u.Port == b.Port;

    private static bool IsRuntimeDeath(string text) =>
        text.Contains("RuntimeError", StringComparison.Ordinal)
        || text.Contains("MONO_WASM", StringComparison.Ordinal)
        || text.Contains("signature mismatch", StringComparison.Ordinal)
        || text.Contains("Aborted(", StringComparison.Ordinal)
        || text.Contains("Unhandled", StringComparison.Ordinal);
}
